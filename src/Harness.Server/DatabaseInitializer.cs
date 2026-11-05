using Npgsql;

internal sealed class DatabaseInitializer(
    IConfiguration configuration,
    DatabaseInitializationReadiness readiness,
    ILogger<DatabaseInitializer> logger) : IHostedService
{
    internal const string LegacyToolOutputPreviewMarker =
        "\n[legacy inline preview truncated to 65536 UTF-8 bytes]";

    internal const string SkillLearningProviderMigrationSql = """
        -- Seed the formerly shared selection exactly once. Explicit clearing must survive restarts.
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid='provider_defaults'::regclass
                AND attname='default_skill_learning_provider_id' AND NOT attisdropped) THEN
                ALTER TABLE provider_defaults ADD COLUMN default_skill_learning_provider_id uuid;
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_skill_learning_fkey
                    FOREIGN KEY (default_skill_learning_provider_id, owner_user_id)
                    REFERENCES providers (id, owner_user_id);
                UPDATE provider_defaults SET default_skill_learning_provider_id=default_goal_ledger_provider_id;
            END IF;
        END
        $migration$;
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

        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS goal_ledger_mode text
            CONSTRAINT runtime_settings_goal_ledger_mode_check
            CHECK (goal_ledger_mode IN ('disabled', 'shadow', 'activeCanary', 'active'));
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS goal_ledger_enable_thinking boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS compaction_enable_thinking boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS goal_ledger_prompt_caching boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS compaction_prompt_caching boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS memory_prompt_caching boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS device_capture_retention_days integer NOT NULL DEFAULT 7
            CONSTRAINT runtime_settings_device_capture_retention_check CHECK (device_capture_retention_days BETWEEN 1 AND 365);
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS skill_learning_prompt_caching boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE runtime_settings ALTER COLUMN goal_ledger_prompt_caching SET DEFAULT TRUE;
        ALTER TABLE runtime_settings ALTER COLUMN compaction_prompt_caching SET DEFAULT TRUE;
        ALTER TABLE runtime_settings ALTER COLUMN memory_prompt_caching SET DEFAULT TRUE;
        ALTER TABLE runtime_settings ALTER COLUMN skill_learning_prompt_caching SET DEFAULT TRUE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS prompt_caching_semantics_version smallint NOT NULL DEFAULT 0;
        UPDATE runtime_settings
        SET goal_ledger_prompt_caching = TRUE,
            compaction_prompt_caching = TRUE,
            memory_prompt_caching = TRUE,
            skill_learning_prompt_caching = TRUE,
            prompt_caching_semantics_version = 1,
            revision = revision + 1,
            updated_at = clock_timestamp()
        WHERE prompt_caching_semantics_version = 0;
        ALTER TABLE runtime_settings ALTER COLUMN prompt_caching_semantics_version SET DEFAULT 1;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS goal_ledger_max_tokens integer NOT NULL DEFAULT 16384
            CONSTRAINT runtime_settings_goal_ledger_max_tokens_check CHECK (goal_ledger_max_tokens BETWEEN 1 AND 131072);
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS foreground_exec_timeout_seconds integer;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS background_exec_timeout_seconds integer;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS interactive_session_limit integer;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS archive_summary_target_characters integer;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS recent_summary_target_characters integer;
        UPDATE runtime_settings
        SET foreground_exec_timeout_seconds = COALESCE(foreground_exec_timeout_seconds, 900),
            background_exec_timeout_seconds = COALESCE(background_exec_timeout_seconds, 3600),
            interactive_session_limit = COALESCE(interactive_session_limit, 3),
            archive_summary_target_characters = COALESCE(
                archive_summary_target_characters, @default_archive_summary_target_characters),
            recent_summary_target_characters = COALESCE(
                recent_summary_target_characters, @default_recent_summary_target_characters)
        WHERE foreground_exec_timeout_seconds IS NULL
           OR background_exec_timeout_seconds IS NULL
           OR interactive_session_limit IS NULL
           OR archive_summary_target_characters IS NULL
           OR recent_summary_target_characters IS NULL;
        ALTER TABLE runtime_settings ALTER COLUMN foreground_exec_timeout_seconds SET DEFAULT 900;
        ALTER TABLE runtime_settings ALTER COLUMN foreground_exec_timeout_seconds SET NOT NULL;
        ALTER TABLE runtime_settings ALTER COLUMN background_exec_timeout_seconds SET DEFAULT 3600;
        ALTER TABLE runtime_settings ALTER COLUMN background_exec_timeout_seconds SET NOT NULL;
        ALTER TABLE runtime_settings ALTER COLUMN interactive_session_limit SET DEFAULT 3;
        ALTER TABLE runtime_settings ALTER COLUMN interactive_session_limit SET NOT NULL;
        ALTER TABLE runtime_settings ALTER COLUMN archive_summary_target_characters SET DEFAULT 4096;
        ALTER TABLE runtime_settings ALTER COLUMN archive_summary_target_characters SET NOT NULL;
        ALTER TABLE runtime_settings ALTER COLUMN recent_summary_target_characters SET DEFAULT 8192;
        ALTER TABLE runtime_settings ALTER COLUMN recent_summary_target_characters SET NOT NULL;
        DO $$ BEGIN
            ALTER TABLE runtime_settings ADD CONSTRAINT runtime_settings_foreground_exec_timeout_check
                CHECK (foreground_exec_timeout_seconds BETWEEN 1 AND 86400);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE runtime_settings ADD CONSTRAINT runtime_settings_background_exec_timeout_check
                CHECK (background_exec_timeout_seconds BETWEEN 1 AND 604800);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE runtime_settings ADD CONSTRAINT runtime_settings_interactive_session_limit_check
                CHECK (interactive_session_limit BETWEEN 1 AND 8);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE runtime_settings ADD CONSTRAINT runtime_settings_archive_summary_target_characters_check
                CHECK (archive_summary_target_characters BETWEEN 512 AND 32768);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE runtime_settings ADD CONSTRAINT runtime_settings_recent_summary_target_characters_check
                CHECK (recent_summary_target_characters BETWEEN 512 AND 32768);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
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
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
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
            UNIQUE (id, owner_user_id)
        );

        ALTER TABLE providers ADD COLUMN IF NOT EXISTS embedding_dimensions integer;
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS configuration jsonb NOT NULL DEFAULT '{}'::jsonb;
        -- Advanced only by EmbeddingSpaceGuard when the served embedding space changes
        -- behind an unchanged record; part of the embedding index fingerprint once nonzero.
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS embedding_space_generation integer NOT NULL DEFAULT 0
            CHECK (embedding_space_generation >= 0);
        ALTER TABLE providers ALTER COLUMN base_url DROP NOT NULL;
        UPDATE providers
        SET configuration = jsonb_strip_nulls(jsonb_build_object(
            'baseUrl', base_url,
            'embeddingDimensions', embedding_dimensions))
        WHERE configuration = '{}'::jsonb
          AND (base_url IS NOT NULL OR embedding_dimensions IS NOT NULL);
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
        DO $migration$
        DECLARE
            constraint_name text;
            actual record;
            expected record;
        BEGIN
            FOR constraint_name IN
                SELECT conname FROM pg_constraint
                WHERE conrelid = 'providers'::regclass
                  AND contype = 'c'
                  AND conname <> 'providers_type_check'
                  AND pg_get_constraintdef(oid) LIKE '%type%llama.cpp%'
            LOOP
                EXECUTE format('ALTER TABLE providers DROP CONSTRAINT %I', constraint_name);
            END LOOP;
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'providers'::regclass
                  AND conname = '__harness_expected_providers_type_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on providers';
            END IF;

            ALTER TABLE providers
                ADD CONSTRAINT __harness_expected_providers_type_check
                CHECK (type = btrim(type) AND char_length(type) BETWEEN 1 AND 100)
                NOT VALID;
            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual FROM pg_constraint
            WHERE conrelid = 'providers'::regclass
              AND conname = 'providers_type_check';
            SELECT contype, conkey, conbin
            INTO STRICT expected FROM pg_constraint
            WHERE conrelid = 'providers'::regclass
              AND conname = '__harness_expected_providers_type_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE providers DROP CONSTRAINT __harness_expected_providers_type_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE providers VALIDATE CONSTRAINT providers_type_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE providers DROP CONSTRAINT providers_type_check;
                END IF;
                ALTER TABLE providers
                    RENAME CONSTRAINT __harness_expected_providers_type_check
                    TO providers_type_check;
                ALTER TABLE providers VALIDATE CONSTRAINT providers_type_check;
            END IF;
        END
        $migration$;
        DO $migration$
        DECLARE
            constraint_name text;
            actual record;
            expected record;
        BEGIN
            FOR constraint_name IN
                SELECT conname FROM pg_constraint
                WHERE conrelid = 'providers'::regclass AND contype = 'c'
                  AND conname <> 'providers_transport_check'
                  AND pg_get_constraintdef(oid, true) =
                      'CHECK (base_url = btrim(base_url) AND char_length(base_url) >= 1 AND char_length(base_url) <= 2000)'
            LOOP
                EXECUTE format('ALTER TABLE providers DROP CONSTRAINT %I', constraint_name);
            END LOOP;
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'providers'::regclass
                  AND conname = '__harness_expected_providers_transport_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on providers';
            END IF;

            ALTER TABLE providers
                ADD CONSTRAINT __harness_expected_providers_transport_check CHECK (
                    base_url IS NULL OR
                    (base_url = btrim(base_url)
                     AND char_length(base_url) BETWEEN 1 AND 2000)) NOT VALID;
            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual FROM pg_constraint
            WHERE conrelid = 'providers'::regclass
              AND conname = 'providers_transport_check';
            SELECT contype, conkey, conbin
            INTO STRICT expected FROM pg_constraint
            WHERE conrelid = 'providers'::regclass
              AND conname = '__harness_expected_providers_transport_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE providers DROP CONSTRAINT __harness_expected_providers_transport_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE providers VALIDATE CONSTRAINT providers_transport_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE providers DROP CONSTRAINT providers_transport_check;
                END IF;
                ALTER TABLE providers
                    RENAME CONSTRAINT __harness_expected_providers_transport_check
                    TO providers_transport_check;
                ALTER TABLE providers VALIDATE CONSTRAINT providers_transport_check;
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'providers'::regclass AND conname = 'providers_embedding_dimensions_check') THEN
                ALTER TABLE providers ADD CONSTRAINT providers_embedding_dimensions_check
                    CHECK (embedding_dimensions IS NULL OR embedding_dimensions BETWEEN 1 AND 4096);
            END IF;
        END
        $migration$;

        CREATE INDEX IF NOT EXISTS providers_owner_order_idx
            ON providers (owner_user_id, display_order, id);

        CREATE TABLE IF NOT EXISTS provider_defaults (
            owner_user_id uuid PRIMARY KEY REFERENCES users (id) ON DELETE CASCADE,
            default_chat_provider_id uuid NOT NULL,
            default_goal_ledger_provider_id uuid,
            default_compaction_provider_id uuid,
            default_memory_curator_provider_id uuid,
            default_embedding_provider_id uuid,
            default_speech_to_text_provider_id uuid,
            default_text_to_speech_provider_id uuid,
            default_image_generation_provider_id uuid,
            FOREIGN KEY (default_chat_provider_id, owner_user_id)
                REFERENCES providers (id, owner_user_id),
            CONSTRAINT provider_defaults_goal_ledger_fkey
                FOREIGN KEY (default_goal_ledger_provider_id, owner_user_id)
                REFERENCES providers (id, owner_user_id),
            FOREIGN KEY (default_compaction_provider_id, owner_user_id)
                REFERENCES providers (id, owner_user_id),
            CONSTRAINT provider_defaults_memory_curator_fkey
                FOREIGN KEY (default_memory_curator_provider_id, owner_user_id)
                REFERENCES providers (id, owner_user_id),
            CONSTRAINT provider_defaults_embedding_fkey
                FOREIGN KEY (default_embedding_provider_id, owner_user_id)
                REFERENCES providers (id, owner_user_id),
            CONSTRAINT provider_defaults_speech_to_text_fkey
                FOREIGN KEY (default_speech_to_text_provider_id, owner_user_id)
                REFERENCES providers (id, owner_user_id),
            CONSTRAINT provider_defaults_text_to_speech_fkey
                FOREIGN KEY (default_text_to_speech_provider_id, owner_user_id)
                REFERENCES providers (id, owner_user_id),
            CONSTRAINT provider_defaults_image_generation_fkey
                FOREIGN KEY (default_image_generation_provider_id, owner_user_id)
                REFERENCES providers (id, owner_user_id)
        );

        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_goal_ledger_provider_id uuid;
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_memory_curator_provider_id uuid;
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_embedding_provider_id uuid;
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_speech_to_text_provider_id uuid;
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_text_to_speech_provider_id uuid;
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_image_generation_provider_id uuid;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'provider_defaults'::regclass AND conname = 'provider_defaults_goal_ledger_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_goal_ledger_fkey
                    FOREIGN KEY (default_goal_ledger_provider_id, owner_user_id)
                    REFERENCES providers (id, owner_user_id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'provider_defaults'::regclass AND conname = 'provider_defaults_memory_curator_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_memory_curator_fkey
                    FOREIGN KEY (default_memory_curator_provider_id, owner_user_id)
                    REFERENCES providers (id, owner_user_id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'provider_defaults'::regclass AND conname = 'provider_defaults_embedding_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_embedding_fkey
                    FOREIGN KEY (default_embedding_provider_id, owner_user_id)
                    REFERENCES providers (id, owner_user_id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'provider_defaults'::regclass AND conname = 'provider_defaults_speech_to_text_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_speech_to_text_fkey
                    FOREIGN KEY (default_speech_to_text_provider_id, owner_user_id)
                    REFERENCES providers (id, owner_user_id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'provider_defaults'::regclass AND conname = 'provider_defaults_text_to_speech_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_text_to_speech_fkey
                    FOREIGN KEY (default_text_to_speech_provider_id, owner_user_id)
                    REFERENCES providers (id, owner_user_id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'provider_defaults'::regclass AND conname = 'provider_defaults_image_generation_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_image_generation_fkey
                    FOREIGN KEY (default_image_generation_provider_id, owner_user_id)
                    REFERENCES providers (id, owner_user_id);
            END IF;
        END
        $migration$;

        CREATE TABLE IF NOT EXISTS provider_registry_imports (
            owner_user_id uuid PRIMARY KEY REFERENCES users (id) ON DELETE CASCADE,
            chat_imported boolean NOT NULL DEFAULT FALSE,
            goal_ledger_imported boolean NOT NULL DEFAULT FALSE,
            compaction_imported boolean NOT NULL DEFAULT FALSE,
            embedding_imported boolean NOT NULL DEFAULT FALSE,
            imported_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );

        ALTER TABLE provider_registry_imports ADD COLUMN IF NOT EXISTS chat_imported boolean;
        ALTER TABLE provider_registry_imports ADD COLUMN IF NOT EXISTS goal_ledger_imported boolean;
        ALTER TABLE provider_registry_imports ADD COLUMN IF NOT EXISTS compaction_imported boolean;
        ALTER TABLE provider_registry_imports ADD COLUMN IF NOT EXISTS embedding_imported boolean;
        -- Rows created by the original all-or-nothing importer represent a completed
        -- snapshot of every legacy section, including sections which were absent.
        UPDATE provider_registry_imports
        SET chat_imported = COALESCE(chat_imported, TRUE),
            compaction_imported = COALESCE(compaction_imported, TRUE),
            embedding_imported = COALESCE(embedding_imported, TRUE),
            goal_ledger_imported = COALESCE(goal_ledger_imported, FALSE);
        ALTER TABLE provider_registry_imports ALTER COLUMN chat_imported SET NOT NULL;
        ALTER TABLE provider_registry_imports ALTER COLUMN chat_imported SET DEFAULT FALSE;
        ALTER TABLE provider_registry_imports ALTER COLUMN goal_ledger_imported SET NOT NULL;
        ALTER TABLE provider_registry_imports ALTER COLUMN goal_ledger_imported SET DEFAULT FALSE;
        ALTER TABLE provider_registry_imports ALTER COLUMN compaction_imported SET NOT NULL;
        ALTER TABLE provider_registry_imports ALTER COLUMN compaction_imported SET DEFAULT FALSE;
        ALTER TABLE provider_registry_imports ALTER COLUMN embedding_imported SET NOT NULL;
        ALTER TABLE provider_registry_imports ALTER COLUMN embedding_imported SET DEFAULT FALSE;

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
            ALTER TABLE agents DROP CONSTRAINT IF EXISTS agents_system_prompt_check;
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
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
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
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (id, owner_user_id, agent_id),
            CHECK (updated_at >= created_at),
            CHECK ((status = 'processing') = (locked_at IS NOT NULL)),
            CHECK ((status = 'processing') = (lease_id IS NOT NULL))
        );

        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS owner_user_id uuid;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS agent_id uuid;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS action text;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS content text;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS content_hash bytea;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS origin text;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS effective_at timestamp with time zone;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS evidence_message_ids uuid[];
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS dream_maintenance_run_id uuid;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS status text;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS attempts integer;
        -- Constant default: metadata-only on upgrade, no table rewrite.
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS unavailable_attempts integer NOT NULL DEFAULT 0;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS available_at timestamp with time zone;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS locked_at timestamp with time zone;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS lease_id uuid;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS last_error text;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS created_at timestamp with time zone;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS updated_at timestamp with time zone;

        -- Replace legacy active-content indexes that used a bytea expression or
        -- deduplicated dreamed work across independent transcript pages.
        DO $migration$
        BEGIN
            IF EXISTS (
                SELECT 1
                FROM pg_index candidate_index
                WHERE candidate_index.indexrelid = to_regclass('memory_write_candidates_active_content_idx')
                  AND (candidate_index.indexprs IS NOT NULL
                    OR pg_get_expr(candidate_index.indpred, candidate_index.indrelid)
                        NOT ILIKE '%explicit%'
                    OR NOT EXISTS (
                      SELECT 1
                      FROM unnest(candidate_index.indkey) AS indexed_column(attnum)
                      JOIN pg_attribute attribute
                        ON attribute.attrelid = candidate_index.indrelid
                       AND attribute.attnum = indexed_column.attnum
                      WHERE attribute.attname = 'origin'))
            ) THEN
                DROP INDEX memory_write_candidates_active_content_idx;
            END IF;
        END
        $migration$;

        UPDATE memory_write_candidates
        SET content_hash = sha256(convert_to(content, 'UTF8'))
        WHERE content_hash IS NULL;
        UPDATE memory_write_candidates SET action = 'remember' WHERE action IS NULL;
        UPDATE memory_write_candidates SET origin = 'explicit' WHERE origin IS NULL;
        UPDATE memory_write_candidates SET effective_at = COALESCE(created_at, clock_timestamp())
        WHERE effective_at IS NULL;
        UPDATE memory_write_candidates SET evidence_message_ids = ARRAY[]::uuid[]
        WHERE evidence_message_ids IS NULL;
        UPDATE memory_write_candidates SET status = 'pending' WHERE status IS NULL;
        UPDATE memory_write_candidates SET attempts = 0 WHERE attempts IS NULL;
        UPDATE memory_write_candidates SET available_at = clock_timestamp() WHERE available_at IS NULL;
        UPDATE memory_write_candidates SET created_at = clock_timestamp() WHERE created_at IS NULL;
        UPDATE memory_write_candidates SET updated_at = created_at WHERE updated_at IS NULL;
        UPDATE memory_write_candidates
        SET lease_id = gen_random_uuid()
        WHERE status = 'processing' AND lease_id IS NULL;
        UPDATE memory_write_candidates
        SET locked_at = clock_timestamp()
        WHERE status = 'processing' AND locked_at IS NULL;
        UPDATE memory_write_candidates
        SET locked_at = NULL, lease_id = NULL
        WHERE status <> 'processing';

        ALTER TABLE memory_write_candidates ALTER COLUMN owner_user_id SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN agent_id SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN action SET DEFAULT 'remember';
        ALTER TABLE memory_write_candidates ALTER COLUMN action SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN content SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN content_hash SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN origin SET DEFAULT 'explicit';
        ALTER TABLE memory_write_candidates ALTER COLUMN origin SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN effective_at SET DEFAULT clock_timestamp();
        ALTER TABLE memory_write_candidates ALTER COLUMN effective_at SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN evidence_message_ids SET DEFAULT ARRAY[]::uuid[];
        ALTER TABLE memory_write_candidates ALTER COLUMN evidence_message_ids SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN status SET DEFAULT 'pending';
        ALTER TABLE memory_write_candidates ALTER COLUMN status SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN attempts SET DEFAULT 0;
        ALTER TABLE memory_write_candidates ALTER COLUMN attempts SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN available_at SET DEFAULT clock_timestamp();
        ALTER TABLE memory_write_candidates ALTER COLUMN available_at SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN created_at SET DEFAULT clock_timestamp();
        ALTER TABLE memory_write_candidates ALTER COLUMN created_at SET NOT NULL;
        ALTER TABLE memory_write_candidates ALTER COLUMN updated_at SET DEFAULT clock_timestamp();
        ALTER TABLE memory_write_candidates ALTER COLUMN updated_at SET NOT NULL;
        DO $$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'memory_write_candidates'::regclass
                  AND conname = 'memory_write_candidates_lease_state_check') THEN
                ALTER TABLE memory_write_candidates
                    ADD CONSTRAINT memory_write_candidates_lease_state_check
                    CHECK ((status = 'processing') = (lease_id IS NOT NULL));
            END IF;
        END $$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_owner_fkey') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_owner_fkey
                    FOREIGN KEY (owner_user_id) REFERENCES users (id) ON DELETE CASCADE;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_agent_fkey') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_agent_fkey
                    FOREIGN KEY (agent_id, owner_user_id) REFERENCES agents (id, owner_user_id) ON DELETE CASCADE;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_scope_key') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_scope_key
                    UNIQUE (id, owner_user_id, agent_id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_content_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_content_check
                    CHECK (content = btrim(content) AND char_length(content) BETWEEN 1 AND 32768);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_action_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_action_check
                    CHECK (action IN ('remember', 'revise', 'forget'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_origin_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_origin_check
                    CHECK (origin IN ('explicit', 'dream'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_evidence_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_evidence_check
                    CHECK ((origin = 'explicit' AND cardinality(evidence_message_ids) = 0)
                        OR (origin = 'dream' AND cardinality(evidence_message_ids) > 0));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_content_hash_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_content_hash_check
                    CHECK (octet_length(content_hash) = 32);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_attempts_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_attempts_check CHECK (attempts >= 0);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_unavailable_attempts_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_unavailable_attempts_check CHECK (unavailable_attempts >= 0);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_last_error_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_last_error_check CHECK (last_error IS NULL OR char_length(last_error) <= 1000);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_updated_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_updated_check CHECK (updated_at >= created_at);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'memory_write_candidates'::regclass AND conname = 'memory_write_candidates_locked_state_check') THEN
                ALTER TABLE memory_write_candidates ADD CONSTRAINT memory_write_candidates_locked_state_check CHECK ((status = 'processing') = (locked_at IS NOT NULL));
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
                WHERE conrelid = 'memory_write_candidates'::regclass
                  AND conname = '__harness_expected_memory_write_candidates_content_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on memory_write_candidates';
            END IF;

            ALTER TABLE memory_write_candidates
                ADD CONSTRAINT __harness_expected_memory_write_candidates_content_check
                CHECK (content = btrim(content) AND char_length(content) BETWEEN 1 AND 32768) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'memory_write_candidates'::regclass
              AND conname = 'memory_write_candidates_content_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'memory_write_candidates'::regclass
              AND conname = '__harness_expected_memory_write_candidates_content_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE memory_write_candidates
                    DROP CONSTRAINT __harness_expected_memory_write_candidates_content_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE memory_write_candidates
                        VALIDATE CONSTRAINT memory_write_candidates_content_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE memory_write_candidates
                        DROP CONSTRAINT memory_write_candidates_content_check;
                END IF;
                ALTER TABLE memory_write_candidates
                    RENAME CONSTRAINT __harness_expected_memory_write_candidates_content_check
                    TO memory_write_candidates_content_check;
                ALTER TABLE memory_write_candidates
                    VALIDATE CONSTRAINT memory_write_candidates_content_check;
            END IF;
        END
        $migration$;

        DO $migration$
        DECLARE constraint_name text;
        BEGIN
            SELECT conname INTO constraint_name
            FROM pg_constraint
            WHERE conrelid = 'memory_write_candidates'::regclass
              AND contype = 'c'
              AND pg_get_constraintdef(oid) LIKE '%status%pending%processing%'
              AND pg_get_constraintdef(oid) NOT LIKE '%failed%'
            LIMIT 1;
            IF constraint_name IS NOT NULL THEN
                EXECUTE format('ALTER TABLE memory_write_candidates DROP CONSTRAINT %I', constraint_name);
            END IF;
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'memory_write_candidates'::regclass
                  AND conname = 'memory_write_candidates_status_check'
                  AND pg_get_constraintdef(oid) NOT LIKE '%curated%') THEN
                ALTER TABLE memory_write_candidates
                    DROP CONSTRAINT memory_write_candidates_status_check;
            END IF;
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'memory_write_candidates'::regclass
                  AND conname = 'memory_write_candidates_status_check') THEN
                ALTER TABLE memory_write_candidates
                    ADD CONSTRAINT memory_write_candidates_status_check
                    CHECK (status IN ('pending', 'processing', 'curated', 'failed'));
            END IF;
        END
        $migration$;

        CREATE INDEX IF NOT EXISTS memory_write_candidates_available_idx
            ON memory_write_candidates (available_at, created_at, id)
            WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS memory_write_candidates_scope_idx
            ON memory_write_candidates (owner_user_id, agent_id, created_at, id);

        -- Keep the oldest active exact duplicate; terminal/deleted work does not block a new candidate.
        WITH ranked_duplicates AS (
            SELECT id, row_number() OVER (
                PARTITION BY owner_user_id, agent_id, origin, action, content
                ORDER BY created_at, id) AS duplicate_rank
            FROM memory_write_candidates
            WHERE status IN ('pending', 'processing') AND origin='explicit'
        )
        DELETE FROM memory_write_candidates queued
        USING ranked_duplicates duplicate
        WHERE queued.id = duplicate.id AND duplicate.duplicate_rank > 1;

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
            IF EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema = current_schema()
                  AND table_name = 'conversations'
                  AND column_name = 'codex_thread_id') THEN
                EXECUTE 'UPDATE conversations
                    SET provider_continuation_id = codex_thread_id
                    WHERE provider_continuation_id IS NULL
                      AND codex_thread_id IS NOT NULL';
            END IF;
        END
        $migration$;
        UPDATE conversations
        SET provider_continuation_fingerprint = repeat('0', 64)
        WHERE provider_continuation_id IS NOT NULL
          AND provider_continuation_fingerprint IS NULL;
        DROP TRIGGER IF EXISTS sync_legacy_conversation_continuation_trigger ON conversations;
        DROP FUNCTION IF EXISTS sync_legacy_conversation_continuation();
        ALTER TABLE conversations DROP CONSTRAINT IF EXISTS conversations_codex_thread_id_check;
        ALTER TABLE conversations DROP CONSTRAINT IF EXISTS __harness_expected_conversations_codex_thread_id_check;
        ALTER TABLE conversations DROP COLUMN IF EXISTS codex_thread_id;
        DO $migration$
        DECLARE
            actual record;
            expected record;
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'conversations'::regclass
                  AND conname = '__harness_expected_conversations_provider_continuation_id_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on conversations';
            END IF;

            ALTER TABLE conversations
                ADD CONSTRAINT __harness_expected_conversations_provider_continuation_id_check CHECK (
                    provider_continuation_id IS NULL OR
                    (provider_continuation_id = btrim(provider_continuation_id)
                     AND char_length(provider_continuation_id) BETWEEN 1 AND 500)) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'conversations'::regclass
              AND conname = 'conversations_provider_continuation_id_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'conversations'::regclass
              AND conname = '__harness_expected_conversations_provider_continuation_id_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE conversations
                    DROP CONSTRAINT __harness_expected_conversations_provider_continuation_id_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE conversations
                        VALIDATE CONSTRAINT conversations_provider_continuation_id_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE conversations
                        DROP CONSTRAINT conversations_provider_continuation_id_check;
                END IF;
                ALTER TABLE conversations
                    RENAME CONSTRAINT __harness_expected_conversations_provider_continuation_id_check
                    TO conversations_provider_continuation_id_check;
                ALTER TABLE conversations
                    VALIDATE CONSTRAINT conversations_provider_continuation_id_check;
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
                    FOREIGN KEY (provider_id, owner_user_id)
                    REFERENCES providers (id, owner_user_id);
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

        DO $migration$
        DECLARE
            actual record;
            expected record;
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'messages'::regclass
                  AND conname = '__harness_expected_messages_role_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on messages';
            END IF;

            ALTER TABLE messages
                ADD CONSTRAINT __harness_expected_messages_role_check
                CHECK (role IN ('user', 'assistant')) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'messages'::regclass
              AND conname = 'messages_role_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'messages'::regclass
              AND conname = '__harness_expected_messages_role_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE messages
                    DROP CONSTRAINT __harness_expected_messages_role_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE messages VALIDATE CONSTRAINT messages_role_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE messages DROP CONSTRAINT messages_role_check;
                END IF;
                ALTER TABLE messages
                    RENAME CONSTRAINT __harness_expected_messages_role_check
                    TO messages_role_check;
                ALTER TABLE messages VALIDATE CONSTRAINT messages_role_check;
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
                WHERE conrelid = 'messages'::regclass
                  AND conname = '__harness_expected_messages_content_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on messages';
            END IF;

            ALTER TABLE messages
                ADD CONSTRAINT __harness_expected_messages_content_check
                CHECK (btrim(content) <> '' AND octet_length(content) <= 1048576) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'messages'::regclass
              AND conname = 'messages_content_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'messages'::regclass
              AND conname = '__harness_expected_messages_content_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE messages
                    DROP CONSTRAINT __harness_expected_messages_content_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE messages VALIDATE CONSTRAINT messages_content_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE messages DROP CONSTRAINT messages_content_check;
                END IF;
                ALTER TABLE messages
                    RENAME CONSTRAINT __harness_expected_messages_content_check
                    TO messages_content_check;
                ALTER TABLE messages VALIDATE CONSTRAINT messages_content_check;
            END IF;
        END
        $migration$;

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

        DO $migration$
        DECLARE
            actual record;
            expected record;
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'runs'::regclass
                  AND conname = '__harness_expected_runs_status_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on runs';
            END IF;

            ALTER TABLE runs
                ADD CONSTRAINT __harness_expected_runs_status_check
                CHECK (status IN ('queued', 'running', 'succeeded', 'failed', 'cancelled')) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'runs'::regclass
              AND conname = 'runs_status_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'runs'::regclass
              AND conname = '__harness_expected_runs_status_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE runs
                    DROP CONSTRAINT __harness_expected_runs_status_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE runs VALIDATE CONSTRAINT runs_status_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE runs DROP CONSTRAINT runs_status_check;
                END IF;
                ALTER TABLE runs
                    RENAME CONSTRAINT __harness_expected_runs_status_check
                    TO runs_status_check;
                ALTER TABLE runs VALIDATE CONSTRAINT runs_status_check;
            END IF;
        END
        $migration$;

        CREATE INDEX IF NOT EXISTS runs_owner_conversation_order_idx
            ON runs (owner_user_id, conversation_id, created_at, id);

        CREATE INDEX IF NOT EXISTS runs_queued_claim_order_idx
            ON runs (created_at, id)
            WHERE status = 'queued';

        ALTER TABLE runs ADD COLUMN IF NOT EXISTS request_id text;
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
        ALTER TABLE runs ALTER COLUMN provider_base_url DROP NOT NULL;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_model text;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS provider_configuration jsonb DEFAULT '{}'::jsonb;
        ALTER TABLE runs ALTER COLUMN provider_configuration DROP NOT NULL;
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
        DECLARE
            has_thread_id boolean;
            has_turn_id boolean;
        BEGIN
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema = current_schema()
                  AND table_name = 'runs'
                  AND column_name = 'codex_thread_id')
            INTO has_thread_id;
            SELECT EXISTS (
                SELECT 1 FROM information_schema.columns
                WHERE table_schema = current_schema()
                  AND table_name = 'runs'
                  AND column_name = 'codex_turn_id')
            INTO has_turn_id;

            IF has_thread_id AND has_turn_id THEN
                EXECUTE 'UPDATE runs
                    SET provider_continuation_id = COALESCE(
                            provider_continuation_id, codex_thread_id),
                        provider_native_turn_id = COALESCE(
                            provider_native_turn_id, codex_turn_id)';
            ELSIF has_thread_id THEN
                EXECUTE 'UPDATE runs
                    SET provider_continuation_id = COALESCE(
                        provider_continuation_id, codex_thread_id)';
            ELSIF has_turn_id THEN
                EXECUTE 'UPDATE runs
                    SET provider_native_turn_id = COALESCE(
                        provider_native_turn_id, codex_turn_id)';
            END IF;
        END
        $migration$;
        DROP TRIGGER IF EXISTS sync_legacy_run_native_ids_trigger ON runs;
        DROP FUNCTION IF EXISTS sync_legacy_run_native_ids();
        ALTER TABLE runs DROP CONSTRAINT IF EXISTS runs_codex_native_ids_check;
        ALTER TABLE runs DROP CONSTRAINT IF EXISTS __harness_expected_runs_codex_native_ids_check;
        ALTER TABLE runs DROP COLUMN IF EXISTS codex_thread_id;
        ALTER TABLE runs DROP COLUMN IF EXISTS codex_turn_id;
        DO $migration$
        DECLARE
            actual record;
            expected record;
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'runs'::regclass
                  AND conname = '__harness_expected_runs_provider_native_ids_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on runs';
            END IF;

            ALTER TABLE runs
                ADD CONSTRAINT __harness_expected_runs_provider_native_ids_check CHECK (
                    (provider_continuation_id IS NULL OR
                     (provider_continuation_id = btrim(provider_continuation_id)
                      AND char_length(provider_continuation_id) BETWEEN 1 AND 500))
                    AND
                    (provider_native_turn_id IS NULL OR
                     (provider_native_turn_id = btrim(provider_native_turn_id)
                      AND char_length(provider_native_turn_id) BETWEEN 1 AND 500))) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'runs'::regclass
              AND conname = 'runs_provider_native_ids_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'runs'::regclass
              AND conname = '__harness_expected_runs_provider_native_ids_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE runs
                    DROP CONSTRAINT __harness_expected_runs_provider_native_ids_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE runs VALIDATE CONSTRAINT runs_provider_native_ids_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE runs DROP CONSTRAINT runs_provider_native_ids_check;
                END IF;
                ALTER TABLE runs
                    RENAME CONSTRAINT __harness_expected_runs_provider_native_ids_check
                    TO runs_provider_native_ids_check;
                ALTER TABLE runs VALIDATE CONSTRAINT runs_provider_native_ids_check;
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid = 'runs'::regclass AND conname = 'runs_request_id_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_request_id_check CHECK (
                    request_id IS NULL OR (
                        request_id = btrim(request_id) AND char_length(request_id) BETWEEN 1 AND 200));
            END IF;
        END
        $migration$;
        -- Run provider IDs identify immutable execution snapshots, not live registry entries.
        ALTER TABLE runs DROP CONSTRAINT IF EXISTS runs_provider_fkey;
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
            kind text NOT NULL CHECK (kind IN ('exec_job','timer')),
            source_id uuid NOT NULL,
            content text NOT NULL CHECK (
                content=btrim(content) AND char_length(content) BETWEEN 1 AND 2000),
            wake_at timestamp with time zone NOT NULL,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            delivered_at timestamp with time zone,
            delivery_kind text CHECK (
                delivery_kind IS NULL OR delivery_kind IN ('steer','boundary','turn','observed')),
            delivered_run_id uuid,
            channel_origin_event_id uuid,
            FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            UNIQUE (kind, source_id),
            CHECK ((delivered_at IS NULL AND delivery_kind IS NULL
                    AND delivered_run_id IS NULL)
                   OR (delivered_at IS NOT NULL AND delivery_kind IS NOT NULL
                       AND delivered_run_id IS NOT NULL)),
            CHECK (delivered_at IS NULL OR delivered_at >= created_at)
        );

        ALTER TABLE conversation_wakes
            ADD COLUMN IF NOT EXISTS channel_origin_event_id uuid;
        ALTER TABLE conversation_wakes
            ADD COLUMN IF NOT EXISTS steering_run_id uuid REFERENCES runs(id) ON DELETE SET NULL;
        ALTER TABLE conversation_wakes DROP CONSTRAINT IF EXISTS conversation_wakes_kind_check;
        ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_kind_check
            CHECK (kind IN ('exec_job','timer','runtime','subagent'));
        ALTER TABLE conversation_wakes DROP CONSTRAINT IF EXISTS conversation_wakes_content_check;
        ALTER TABLE conversation_wakes ADD CONSTRAINT conversation_wakes_content_check CHECK (
            content=btrim(content) AND char_length(content) BETWEEN 1 AND CASE WHEN kind='subagent' THEN 10000 ELSE 2000 END);
        ALTER TABLE conversation_wakes
            DROP CONSTRAINT IF EXISTS conversation_wakes_delivery_kind_check;
        ALTER TABLE conversation_wakes
            ADD CONSTRAINT conversation_wakes_delivery_kind_check CHECK (
                delivery_kind IS NULL
                OR delivery_kind IN ('steer','boundary','turn','observed'));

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
            schedule_offset_seconds integer NOT NULL CHECK (
                schedule_offset_seconds BETWEEN 0 AND 86399),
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

        CREATE INDEX IF NOT EXISTS cron_jobs_due_idx
            ON cron_jobs (next_run_at, id);

        ALTER TABLE cron_jobs ADD COLUMN IF NOT EXISTS isolated boolean;
        UPDATE cron_jobs SET isolated=false WHERE isolated IS NULL;
        ALTER TABLE cron_jobs ALTER COLUMN isolated SET DEFAULT false;
        ALTER TABLE cron_jobs ALTER COLUMN isolated SET NOT NULL;

        ALTER TABLE cron_jobs ADD COLUMN IF NOT EXISTS one_shot boolean;
        ALTER TABLE cron_jobs ADD COLUMN IF NOT EXISTS one_shot_run_id uuid;
        UPDATE cron_jobs SET one_shot=false WHERE one_shot IS NULL;
        ALTER TABLE cron_jobs ALTER COLUMN one_shot SET DEFAULT false;
        ALTER TABLE cron_jobs ALTER COLUMN one_shot SET NOT NULL;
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

        ALTER TABLE cron_job_runs
            ADD COLUMN IF NOT EXISTS cancellation_requested_at timestamp with time zone;
        UPDATE cron_job_runs
        SET cancellation_requested_at=timed_out_at
        WHERE timed_out_at IS NOT NULL AND cancellation_requested_at IS NULL;
        DO $$ BEGIN
            ALTER TABLE cron_job_runs
                ADD CONSTRAINT cron_job_runs_cancellation_requested_check CHECK (
                    cancellation_requested_at IS NULL
                    OR cancellation_requested_at >= created_at);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE cron_job_runs
                ADD CONSTRAINT cron_job_runs_timeout_request_check CHECK (
                    timed_out_at IS NULL OR (
                        cancellation_requested_at IS NOT NULL
                        AND timed_out_at >= cancellation_requested_at));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        CREATE INDEX IF NOT EXISTS cron_job_runs_job_created_idx
            ON cron_job_runs (cron_job_id, created_at DESC, run_id DESC);

        ALTER TABLE messages ADD COLUMN IF NOT EXISTS owner_user_id uuid;

        UPDATE messages m
        SET owner_user_id = c.owner_user_id
        FROM conversations c
        WHERE c.id = m.conversation_id
          AND m.owner_user_id IS NULL;

        ALTER TABLE messages ALTER COLUMN owner_user_id SET NOT NULL;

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

        ALTER TABLE agent_memories ADD COLUMN IF NOT EXISTS content_hash bytea;
        ALTER TABLE agent_memories ADD COLUMN IF NOT EXISTS embedding_provider text NOT NULL DEFAULT 'legacy';
        ALTER TABLE agent_memories ADD COLUMN IF NOT EXISTS index_version integer NOT NULL DEFAULT 1;
        ALTER TABLE agent_memories ADD COLUMN IF NOT EXISTS embedded_at timestamp with time zone NOT NULL DEFAULT clock_timestamp();
        ALTER TABLE agent_memories ADD COLUMN IF NOT EXISTS updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp();

        DO $migration$
        DECLARE
            actual record;
            expected record;
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'agent_memories'::regclass
                  AND conname = '__harness_expected_agent_memories_content_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on agent_memories';
            END IF;

            ALTER TABLE agent_memories
                ADD CONSTRAINT __harness_expected_agent_memories_content_check
                CHECK (btrim(content) <> '' AND octet_length(content) <= 1048576) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'agent_memories'::regclass
              AND conname = 'agent_memories_content_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'agent_memories'::regclass
              AND conname = '__harness_expected_agent_memories_content_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE agent_memories
                    DROP CONSTRAINT __harness_expected_agent_memories_content_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE agent_memories VALIDATE CONSTRAINT agent_memories_content_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE agent_memories DROP CONSTRAINT agent_memories_content_check;
                END IF;
                ALTER TABLE agent_memories
                    RENAME CONSTRAINT __harness_expected_agent_memories_content_check
                    TO agent_memories_content_check;
                ALTER TABLE agent_memories VALIDATE CONSTRAINT agent_memories_content_check;
            END IF;
        END
        $migration$;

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
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            available_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            locked_at timestamp with time zone,
            lease_id uuid,
            last_error text CHECK (last_error IS NULL OR char_length(last_error) <= 1000),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS memory_id uuid;
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS lease_id uuid;
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS failure_attempts integer NOT NULL DEFAULT 0
            CHECK(failure_attempts BETWEEN 0 AND 8);
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS failure_kind text
            CHECK(failure_kind IN ('transient','permanent','configuration','protocol','unexpected'));
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS failure_code text
            CHECK(failure_code IS NULL OR failure_code ~ '^[a-z_0-9]{1,80}$');
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS quarantined_at timestamp with time zone;
        ALTER TABLE memory_index_jobs ADD COLUMN IF NOT EXISTS provider_fingerprint bytea
            CHECK(provider_fingerprint IS NULL OR octet_length(provider_fingerprint)=32);
        UPDATE memory_index_jobs SET lease_id=gen_random_uuid()
        WHERE locked_at IS NOT NULL AND lease_id IS NULL;
        UPDATE memory_index_jobs SET lease_id=NULL WHERE locked_at IS NULL;
        DO $$ BEGIN
            ALTER TABLE memory_index_jobs ADD CONSTRAINT memory_index_jobs_lease_check
                CHECK ((locked_at IS NULL) = (lease_id IS NULL));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        CREATE INDEX IF NOT EXISTS memory_index_jobs_available_idx
            ON memory_index_jobs (available_at, created_at, source_message_id);

        CREATE OR REPLACE FUNCTION harness_enqueue_memory_index()
        RETURNS trigger
        LANGUAGE plpgsql
        AS $function$
        BEGIN
            IF NEW.role IN ('user', 'assistant') THEN
                DELETE FROM memory_dream_receipts
                WHERE source_message_id = NEW.id;
                INSERT INTO memory_index_jobs (source_message_id, memory_id)
                SELECT NEW.id, COALESCE(
                    (SELECT memory_id FROM agent_memories WHERE source_message_id=NEW.id),
                    (SELECT memory_id FROM memory_index_retirements WHERE source_message_id=NEW.id))
                ON CONFLICT (source_message_id) DO UPDATE
                SET available_at = clock_timestamp(),
                    memory_id = COALESCE(memory_index_jobs.memory_id, EXCLUDED.memory_id),
                    locked_at = NULL,
                    lease_id = NULL,
                    last_error = NULL,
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
        DECLARE
            actual record;
            local_columns smallint[];
            referenced_columns smallint[];
        BEGIN
            SELECT ARRAY[
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'messages'::regclass AND attname = 'conversation_id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'messages'::regclass AND attname = 'owner_user_id')
            ]::smallint[] INTO local_columns;
            SELECT ARRAY[
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'conversations'::regclass AND attname = 'id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'conversations'::regclass AND attname = 'owner_user_id')
            ]::smallint[] INTO referenced_columns;

            SELECT oid, contype, conkey, confrelid, confkey, confupdtype, confdeltype,
                   confmatchtype, condeferrable, condeferred, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'messages'::regclass
              AND conname = 'messages_owner_conversation_fkey';

            IF actual.oid IS NOT NULL
               AND (actual.contype <> 'f'
                    OR actual.conkey <> local_columns
                    OR actual.confrelid <> 'conversations'::regclass
                    OR actual.confkey <> referenced_columns
                    OR actual.confupdtype <> 'a'
                    OR actual.confdeltype <> 'c'
                    OR actual.confmatchtype <> 's'
                    OR actual.condeferrable
                    OR actual.condeferred) THEN
                ALTER TABLE messages
                    DROP CONSTRAINT messages_owner_conversation_fkey CASCADE;
                actual.oid := NULL;
            END IF;

            IF actual.oid IS NULL THEN
                ALTER TABLE messages
                    ADD CONSTRAINT messages_owner_conversation_fkey
                    FOREIGN KEY (conversation_id, owner_user_id)
                    REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE;
            ELSIF NOT actual.convalidated THEN
                ALTER TABLE messages VALIDATE CONSTRAINT messages_owner_conversation_fkey;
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
        DECLARE
            actual record;
            expected record;
        BEGIN
            IF EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'messages'::regclass
                  AND conname = '__harness_expected_messages_run_role_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on messages';
            END IF;

            ALTER TABLE messages
                ADD CONSTRAINT __harness_expected_messages_run_role_check
                CHECK (run_id IS NULL OR role IN ('user', 'assistant')) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'messages'::regclass
              AND conname = 'messages_run_role_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'messages'::regclass
              AND conname = '__harness_expected_messages_run_role_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE messages
                    DROP CONSTRAINT __harness_expected_messages_run_role_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE messages VALIDATE CONSTRAINT messages_run_role_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE messages DROP CONSTRAINT messages_run_role_check;
                END IF;
                ALTER TABLE messages
                    RENAME CONSTRAINT __harness_expected_messages_run_role_check
                    TO messages_run_role_check;
                ALTER TABLE messages VALIDATE CONSTRAINT messages_run_role_check;
            END IF;
        END
        $migration$;

        DO $migration$
        DECLARE
            actual record;
            local_columns smallint[];
            referenced_columns smallint[];
        BEGIN
            SELECT ARRAY[
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'messages'::regclass AND attname = 'run_id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'messages'::regclass AND attname = 'owner_user_id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'messages'::regclass AND attname = 'conversation_id')
            ]::smallint[] INTO local_columns;
            SELECT ARRAY[
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'runs'::regclass AND attname = 'id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'runs'::regclass AND attname = 'owner_user_id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'runs'::regclass AND attname = 'conversation_id')
            ]::smallint[] INTO referenced_columns;

            SELECT oid, contype, conkey, confrelid, confkey, confupdtype, confdeltype,
                   confmatchtype, condeferrable, condeferred, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'messages'::regclass
              AND conname = 'messages_run_identity_fkey';

            IF actual.oid IS NOT NULL
               AND (actual.contype <> 'f'
                    OR actual.conkey <> local_columns
                    OR actual.confrelid <> 'runs'::regclass
                    OR actual.confkey <> referenced_columns
                    OR actual.confupdtype <> 'a'
                    OR actual.confdeltype <> 'c'
                    OR actual.confmatchtype <> 's'
                    OR actual.condeferrable
                    OR actual.condeferred) THEN
                ALTER TABLE messages DROP CONSTRAINT messages_run_identity_fkey;
                actual.oid := NULL;
            END IF;

            IF actual.oid IS NULL THEN
                ALTER TABLE messages
                    ADD CONSTRAINT messages_run_identity_fkey
                    FOREIGN KEY (run_id, owner_user_id, conversation_id)
                    REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE;
            ELSIF NOT actual.convalidated THEN
                ALTER TABLE messages VALIDATE CONSTRAINT messages_run_identity_fkey;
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

        DO $migration$
        DECLARE
            incompatible_columns text;
        BEGIN
            SELECT string_agg(expected.name, ', ' ORDER BY expected.name)
            INTO incompatible_columns
            FROM (VALUES
                ('id', 'uuid'::regtype),
                ('owner_user_id', 'uuid'::regtype),
                ('conversation_id', 'uuid'::regtype),
                ('run_id', 'uuid'::regtype),
                ('run_sequence', 'integer'::regtype),
                ('content', 'text'::regtype),
                ('created_at', 'timestamp with time zone'::regtype)
            ) expected(name, type_oid)
            LEFT JOIN pg_attribute actual
              ON actual.attrelid = 'reasoning_messages'::regclass
             AND actual.attname = expected.name
             AND NOT actual.attisdropped
            WHERE actual.attnum IS NULL OR actual.atttypid <> expected.type_oid;

            IF incompatible_columns IS NOT NULL THEN
                RAISE EXCEPTION 'reasoning_messages has missing or incompatible canonical columns: %',
                    incompatible_columns;
            END IF;
        END
        $migration$;

        DO $migration$
        DECLARE
            canonical_names text[] := ARRAY[
                'reasoning_messages_pkey',
                'reasoning_messages_owner_user_fkey',
                'reasoning_messages_owner_conversation_fkey',
                'reasoning_messages_run_identity_fkey',
                'reasoning_messages_run_sequence_check',
                'reasoning_messages_content_check',
                'reasoning_messages_run_id_run_sequence_key'
            ];
            conflicting_name text;
        BEGIN
            SELECT conname INTO conflicting_name
            FROM pg_constraint
            WHERE conname = ANY(canonical_names)
              AND conrelid <> 'reasoning_messages'::regclass
              AND connamespace = current_schema()::regnamespace
            ORDER BY conname
            LIMIT 1;

            IF conflicting_name IS NOT NULL THEN
                RAISE EXCEPTION 'reserved reasoning constraint name exists on another table: %',
                    conflicting_name;
            END IF;
        END
        $migration$;

        ALTER TABLE reasoning_messages ALTER COLUMN id SET NOT NULL;
        ALTER TABLE reasoning_messages ALTER COLUMN owner_user_id SET NOT NULL;
        ALTER TABLE reasoning_messages ALTER COLUMN conversation_id SET NOT NULL;
        ALTER TABLE reasoning_messages ALTER COLUMN run_id SET NOT NULL;
        ALTER TABLE reasoning_messages ALTER COLUMN run_sequence SET NOT NULL;
        ALTER TABLE reasoning_messages ALTER COLUMN content SET NOT NULL;
        ALTER TABLE reasoning_messages ALTER COLUMN created_at SET NOT NULL;
        ALTER TABLE reasoning_messages ALTER COLUMN created_at SET DEFAULT clock_timestamp();

        DO $migration$
        DECLARE
            actual record;
            id_column smallint;
        BEGIN
            SELECT attnum INTO STRICT id_column
            FROM pg_attribute
            WHERE attrelid = 'reasoning_messages'::regclass AND attname = 'id';

            SELECT oid, contype, conkey
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'reasoning_messages'::regclass
              AND conname = 'reasoning_messages_pkey';

            IF actual.oid IS NOT NULL
               AND (actual.contype <> 'p' OR actual.conkey <> ARRAY[id_column]::smallint[]) THEN
                ALTER TABLE reasoning_messages DROP CONSTRAINT reasoning_messages_pkey;
                actual.oid := NULL;
            END IF;

            IF actual.oid IS NULL THEN
                ALTER TABLE reasoning_messages
                    ADD CONSTRAINT reasoning_messages_pkey PRIMARY KEY (id);
            END IF;
        END
        $migration$;

        DO $migration$
        DECLARE
            actual record;
            local_columns smallint[];
            referenced_columns smallint[];
        BEGIN
            SELECT ARRAY[(SELECT attnum FROM pg_attribute
                          WHERE attrelid = 'reasoning_messages'::regclass AND attname = 'owner_user_id')]
                ::smallint[] INTO local_columns;
            SELECT ARRAY[(SELECT attnum FROM pg_attribute
                          WHERE attrelid = 'users'::regclass AND attname = 'id')]
                ::smallint[] INTO referenced_columns;

            SELECT oid, contype, conkey, confrelid, confkey, confupdtype, confdeltype,
                   confmatchtype, condeferrable, condeferred, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'reasoning_messages'::regclass
              AND conname = 'reasoning_messages_owner_user_fkey';

            IF actual.oid IS NOT NULL
               AND (actual.contype <> 'f'
                    OR actual.conkey <> local_columns
                    OR actual.confrelid <> 'users'::regclass
                    OR actual.confkey <> referenced_columns
                    OR actual.confupdtype <> 'a'
                    OR actual.confdeltype <> 'c'
                    OR actual.confmatchtype <> 's'
                    OR actual.condeferrable
                    OR actual.condeferred) THEN
                ALTER TABLE reasoning_messages
                    DROP CONSTRAINT reasoning_messages_owner_user_fkey;
                actual.oid := NULL;
            END IF;

            IF actual.oid IS NULL THEN
                ALTER TABLE reasoning_messages
                    ADD CONSTRAINT reasoning_messages_owner_user_fkey
                    FOREIGN KEY (owner_user_id) REFERENCES users (id) ON DELETE CASCADE;
            ELSIF NOT actual.convalidated THEN
                ALTER TABLE reasoning_messages
                    VALIDATE CONSTRAINT reasoning_messages_owner_user_fkey;
            END IF;
        END
        $migration$;

        DO $migration$
        DECLARE
            actual record;
            local_columns smallint[];
            referenced_columns smallint[];
        BEGIN
            SELECT ARRAY[
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'reasoning_messages'::regclass AND attname = 'conversation_id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'reasoning_messages'::regclass AND attname = 'owner_user_id')
            ]::smallint[] INTO local_columns;
            SELECT ARRAY[
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'conversations'::regclass AND attname = 'id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'conversations'::regclass AND attname = 'owner_user_id')
            ]::smallint[] INTO referenced_columns;

            SELECT oid, contype, conkey, confrelid, confkey, confupdtype, confdeltype,
                   confmatchtype, condeferrable, condeferred, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'reasoning_messages'::regclass
              AND conname = 'reasoning_messages_owner_conversation_fkey';

            IF actual.oid IS NOT NULL
               AND (actual.contype <> 'f'
                    OR actual.conkey <> local_columns
                    OR actual.confrelid <> 'conversations'::regclass
                    OR actual.confkey <> referenced_columns
                    OR actual.confupdtype <> 'a'
                    OR actual.confdeltype <> 'c'
                    OR actual.confmatchtype <> 's'
                    OR actual.condeferrable
                    OR actual.condeferred) THEN
                ALTER TABLE reasoning_messages
                    DROP CONSTRAINT reasoning_messages_owner_conversation_fkey;
                actual.oid := NULL;
            END IF;

            IF actual.oid IS NULL THEN
                ALTER TABLE reasoning_messages
                    ADD CONSTRAINT reasoning_messages_owner_conversation_fkey
                    FOREIGN KEY (conversation_id, owner_user_id)
                    REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE;
            ELSIF NOT actual.convalidated THEN
                ALTER TABLE reasoning_messages
                    VALIDATE CONSTRAINT reasoning_messages_owner_conversation_fkey;
            END IF;
        END
        $migration$;

        DO $migration$
        DECLARE
            actual record;
            local_columns smallint[];
            referenced_columns smallint[];
        BEGIN
            SELECT ARRAY[
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'reasoning_messages'::regclass AND attname = 'run_id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'reasoning_messages'::regclass AND attname = 'owner_user_id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'reasoning_messages'::regclass AND attname = 'conversation_id')
            ]::smallint[] INTO local_columns;
            SELECT ARRAY[
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'runs'::regclass AND attname = 'id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'runs'::regclass AND attname = 'owner_user_id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'runs'::regclass AND attname = 'conversation_id')
            ]::smallint[] INTO referenced_columns;

            SELECT oid, contype, conkey, confrelid, confkey, confupdtype, confdeltype,
                   confmatchtype, condeferrable, condeferred, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'reasoning_messages'::regclass
              AND conname = 'reasoning_messages_run_identity_fkey';

            IF actual.oid IS NOT NULL
               AND (actual.contype <> 'f'
                    OR actual.conkey <> local_columns
                    OR actual.confrelid <> 'runs'::regclass
                    OR actual.confkey <> referenced_columns
                    OR actual.confupdtype <> 'a'
                    OR actual.confdeltype <> 'c'
                    OR actual.confmatchtype <> 's'
                    OR actual.condeferrable
                    OR actual.condeferred) THEN
                ALTER TABLE reasoning_messages
                    DROP CONSTRAINT reasoning_messages_run_identity_fkey;
                actual.oid := NULL;
            END IF;

            IF actual.oid IS NULL THEN
                ALTER TABLE reasoning_messages
                    ADD CONSTRAINT reasoning_messages_run_identity_fkey
                    FOREIGN KEY (run_id, owner_user_id, conversation_id)
                    REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE;
            ELSIF NOT actual.convalidated THEN
                ALTER TABLE reasoning_messages
                    VALIDATE CONSTRAINT reasoning_messages_run_identity_fkey;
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
                WHERE conrelid = 'reasoning_messages'::regclass
                  AND conname = '__harness_expected_reasoning_run_sequence_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on reasoning_messages';
            END IF;

            ALTER TABLE reasoning_messages
                ADD CONSTRAINT __harness_expected_reasoning_run_sequence_check
                CHECK (run_sequence >= 0) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'reasoning_messages'::regclass
              AND conname = 'reasoning_messages_run_sequence_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'reasoning_messages'::regclass
              AND conname = '__harness_expected_reasoning_run_sequence_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE reasoning_messages
                    DROP CONSTRAINT __harness_expected_reasoning_run_sequence_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE reasoning_messages
                        VALIDATE CONSTRAINT reasoning_messages_run_sequence_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE reasoning_messages
                        DROP CONSTRAINT reasoning_messages_run_sequence_check;
                END IF;
                ALTER TABLE reasoning_messages
                    RENAME CONSTRAINT __harness_expected_reasoning_run_sequence_check
                    TO reasoning_messages_run_sequence_check;
                ALTER TABLE reasoning_messages
                    VALIDATE CONSTRAINT reasoning_messages_run_sequence_check;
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
                WHERE conrelid = 'reasoning_messages'::regclass
                  AND conname = '__harness_expected_reasoning_content_check'
            ) THEN
                RAISE EXCEPTION 'reserved migration constraint already exists on reasoning_messages';
            END IF;

            ALTER TABLE reasoning_messages
                ADD CONSTRAINT __harness_expected_reasoning_content_check
                CHECK (octet_length(content) BETWEEN 1 AND 1048576) NOT VALID;

            SELECT oid, contype, conkey, conbin, convalidated
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'reasoning_messages'::regclass
              AND conname = 'reasoning_messages_content_check';

            SELECT contype, conkey, conbin
            INTO STRICT expected
            FROM pg_constraint
            WHERE conrelid = 'reasoning_messages'::regclass
              AND conname = '__harness_expected_reasoning_content_check';

            IF actual.oid IS NOT NULL
               AND actual.contype = expected.contype
               AND actual.conkey = expected.conkey
               AND actual.conbin = expected.conbin THEN
                ALTER TABLE reasoning_messages
                    DROP CONSTRAINT __harness_expected_reasoning_content_check;
                IF NOT actual.convalidated THEN
                    ALTER TABLE reasoning_messages
                        VALIDATE CONSTRAINT reasoning_messages_content_check;
                END IF;
            ELSE
                IF actual.oid IS NOT NULL THEN
                    ALTER TABLE reasoning_messages
                        DROP CONSTRAINT reasoning_messages_content_check;
                END IF;
                ALTER TABLE reasoning_messages
                    RENAME CONSTRAINT __harness_expected_reasoning_content_check
                    TO reasoning_messages_content_check;
                ALTER TABLE reasoning_messages
                    VALIDATE CONSTRAINT reasoning_messages_content_check;
            END IF;
        END
        $migration$;

        DO $migration$
        DECLARE
            actual record;
            key_columns smallint[];
        BEGIN
            SELECT ARRAY[
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'reasoning_messages'::regclass AND attname = 'run_id'),
                (SELECT attnum FROM pg_attribute WHERE attrelid = 'reasoning_messages'::regclass AND attname = 'run_sequence')
            ]::smallint[] INTO key_columns;

            SELECT oid, contype, conkey
            INTO actual
            FROM pg_constraint
            WHERE conrelid = 'reasoning_messages'::regclass
              AND conname = 'reasoning_messages_run_id_run_sequence_key';

            IF actual.oid IS NOT NULL
               AND (actual.contype <> 'u' OR actual.conkey <> key_columns) THEN
                ALTER TABLE reasoning_messages
                    DROP CONSTRAINT reasoning_messages_run_id_run_sequence_key;
                actual.oid := NULL;
            END IF;

            IF actual.oid IS NULL THEN
                ALTER TABLE reasoning_messages
                    ADD CONSTRAINT reasoning_messages_run_id_run_sequence_key
                    UNIQUE (run_id, run_sequence);
            END IF;
        END
        $migration$;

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

        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS run_sequence integer;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_turn_id uuid;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_tool_name text;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_arguments_json text;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_result_content text;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS assistant_message_id uuid;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_pair_summary text;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_pair_summarized_at timestamp with time zone;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_pair_compacted_at timestamp with time zone;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS raw_payload_retired_at timestamp with time zone;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_received_tool_name text;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_received_arguments_json text;
        ALTER TABLE tool_executions ADD COLUMN IF NOT EXISTS provider_correction_note text;
        UPDATE tool_executions
        SET provider_tool_name = CASE provider_tool_name
            WHEN 'read_file' THEN 'file_read'
            WHEN 'edit_file' THEN 'file_edit'
            WHEN 'create_file' THEN 'file_create'
        END
        WHERE provider_tool_name IN ('read_file', 'edit_file', 'create_file');
        UPDATE tool_executions
        SET provider_pair_compacted_at = provider_pair_summarized_at
        WHERE provider_pair_summary IS NOT NULL
          AND provider_pair_summarized_at IS NOT NULL
          AND provider_pair_compacted_at IS DISTINCT FROM provider_pair_summarized_at;

        UPDATE tool_executions te
        SET assistant_message_id = NULL
        WHERE assistant_message_id IS NOT NULL
          AND NOT EXISTS (
              SELECT 1 FROM messages m
              WHERE m.id = te.assistant_message_id
                AND m.owner_user_id = te.owner_user_id
                AND m.conversation_id = te.conversation_id
                AND m.run_id = te.run_id
                AND m.role = 'assistant');

        DO $migration$
        BEGIN
            IF EXISTS (
                SELECT 1
                FROM pg_constraint
                WHERE conrelid = 'tool_executions'::regclass
                  AND conname = 'tool_executions_assistant_message_fkey'
            ) THEN
                ALTER TABLE tool_executions
                    DROP CONSTRAINT tool_executions_assistant_message_fkey;
            END IF;
        END
        $migration$;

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
        UPDATE tool_executions
        SET run_sequence = sequence
        WHERE run_sequence IS NULL;
        ALTER TABLE tool_executions ALTER COLUMN run_sequence SET NOT NULL;

        ALTER TABLE tool_executions
            ADD COLUMN IF NOT EXISTS requested_at timestamp with time zone;
        UPDATE tool_executions
        SET requested_at = started_at
        WHERE requested_at IS NULL;
        ALTER TABLE tool_executions
            ALTER COLUMN requested_at SET DEFAULT clock_timestamp(),
            ALTER COLUMN requested_at SET NOT NULL,
            ALTER COLUMN started_at DROP NOT NULL,
            ALTER COLUMN started_at DROP DEFAULT;

        CREATE OR REPLACE FUNCTION pg_temp.harness_bound_legacy_tool_preview(
            value text, marker text, max_bytes integer)
        RETURNS text
        LANGUAGE plpgsql
        IMMUTABLE
        STRICT
        AS $function$
        DECLARE
            prefix_bytes integer := max_bytes - octet_length(marker);
            low integer := 0;
            high integer := LEAST(char_length(value), prefix_bytes);
            middle integer;
        BEGIN
            IF octet_length(value) <= max_bytes THEN
                RETURN value;
            END IF;
            IF prefix_bytes < 0 THEN
                RAISE EXCEPTION 'legacy tool output marker exceeds preview limit';
            END IF;

            WHILE low < high LOOP
                middle := (low + high + 1) / 2;
                IF octet_length(left(value, middle)) <= prefix_bytes THEN
                    low := middle;
                ELSE
                    high := middle - 1;
                END IF;
            END LOOP;
            RETURN left(value, low) || marker;
        END
        $function$;

        -- Before replacing the legacy character-count checks, retain the complete
        -- provider-visible result when it only existed in stdout. stdout/stderr are
        -- bounded previews in the current schema; provider_result_content is the
        -- durable provider transcript and must never be shortened during this repair.
        UPDATE tool_executions
        SET provider_result_content = stdout
        WHERE provider_result_content IS NULL
          AND status NOT IN ('pending', 'running')
          AND octet_length(stdout) > 65536;

        UPDATE tool_executions
        SET stdout = pg_temp.harness_bound_legacy_tool_preview(
                stdout, @legacy_tool_output_preview_marker, 65536),
            stderr = pg_temp.harness_bound_legacy_tool_preview(
                stderr, @legacy_tool_output_preview_marker, 65536)
        WHERE octet_length(stdout) > 65536
           OR octet_length(stderr) > 65536;

        CREATE TEMPORARY TABLE expected_tool_execution_checks (
            sequence integer,
            run_sequence integer,
            provider_call_id text,
            provider_tool_name text,
            provider_arguments_json text,
            provider_result_content text,
            provider_pair_summary text,
            provider_turn_id uuid,
            assistant_message_id uuid,
            provider_pair_summarized_at timestamp with time zone,
            provider_pair_compacted_at timestamp with time zone,
            raw_payload_retired_at timestamp with time zone,
            provider_received_tool_name text,
            provider_received_arguments_json text,
            provider_correction_note text,
            command text,
            status text,
            stdout text,
            stderr text,
            error text,
            exit_code integer,
            requested_at timestamp with time zone,
            started_at timestamp with time zone,
            completed_at timestamp with time zone,
            CONSTRAINT tool_executions_sequence_check CHECK (sequence > 0),
            CONSTRAINT tool_executions_run_sequence_check CHECK (run_sequence >= 0),
            CONSTRAINT tool_executions_provider_call_id_check CHECK (
                provider_call_id = btrim(provider_call_id)
                AND char_length(provider_call_id) BETWEEN 1 AND 200),
            CONSTRAINT tool_executions_provider_tool_name_check CHECK (
                provider_tool_name IS NULL OR
                (provider_tool_name = btrim(provider_tool_name)
                 AND char_length(provider_tool_name) BETWEEN 1 AND 100)),
            CONSTRAINT tool_executions_provider_arguments_json_check CHECK (
                provider_arguments_json IS NULL OR
                octet_length(provider_arguments_json) BETWEEN 1 AND 1048576),
            CONSTRAINT tool_executions_provider_result_content_check CHECK (
                provider_result_content IS NULL OR
                octet_length(provider_result_content) BETWEEN 1 AND 1048576),
            CONSTRAINT tool_executions_provider_pair_summary_check CHECK (
                provider_pair_summary IS NULL OR
                octet_length(provider_pair_summary) BETWEEN 1 AND 1048576),
            CONSTRAINT tool_executions_command_check CHECK (
                command IS NULL OR
                (btrim(command) <> '' AND char_length(command) <= 16384)),
            CONSTRAINT tool_executions_status_check CHECK (status IN (
                'pending', 'running', 'succeeded', 'failed', 'timed_out',
                'malformed_arguments', 'execution_failed')),
            CONSTRAINT tool_executions_stdout_check CHECK (octet_length(stdout) <= 65536),
            CONSTRAINT tool_executions_stderr_check CHECK (octet_length(stderr) <= 65536),
            CONSTRAINT tool_executions_error_check CHECK (
                error IS NULL OR char_length(error) <= 1000),
            CONSTRAINT tool_executions_lifecycle_times_check CHECK (
                (status = 'pending' AND started_at IS NULL AND completed_at IS NULL)
                OR (status = 'running' AND started_at IS NOT NULL AND completed_at IS NULL)
                OR (status NOT IN ('pending', 'running') AND completed_at IS NOT NULL
                    AND completed_at >= COALESCE(started_at, requested_at))),
            CONSTRAINT tool_executions_command_status_check CHECK (
                (status = 'malformed_arguments') = (command IS NULL)),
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
                         AND raw_payload_retired_at >= provider_pair_compacted_at + interval '120 days')))
        ) ON COMMIT DROP;

        CREATE TEMPORARY TABLE legacy_tool_execution_checks (
            command text,
            status text,
            started_at timestamp with time zone,
            completed_at timestamp with time zone,
            CONSTRAINT legacy_tool_executions_lifecycle_check CHECK (
                (status = 'running') = (completed_at IS NULL)),
            CONSTRAINT legacy_tool_executions_command_status_check CHECK (
                (status = 'malformed_arguments') = (command IS NULL)),
            CONSTRAINT legacy_tool_executions_completion_order_check CHECK (
                status = 'running' OR completed_at >= started_at)
        ) ON COMMIT DROP;

        DO $migration$
        DECLARE
            expected record;
            actual record;
        BEGIN
            FOR expected IN
                SELECT conname, pg_get_constraintdef(oid, true) AS definition
                FROM pg_constraint
                WHERE conrelid = 'expected_tool_execution_checks'::regclass
                  AND contype = 'c'
                ORDER BY conname
            LOOP
                SELECT oid, pg_get_constraintdef(oid, true) AS definition, convalidated
                INTO actual
                FROM pg_constraint
                WHERE conrelid = 'tool_executions'::regclass
                  AND contype = 'c'
                  AND conname = expected.conname;

                IF actual.oid IS NULL OR
                   regexp_replace(actual.definition, '[[:space:]]+', '', 'g') <>
                   regexp_replace(expected.definition, '[[:space:]]+', '', 'g') THEN
                    IF actual.oid IS NOT NULL THEN
                        EXECUTE format(
                            'ALTER TABLE tool_executions DROP CONSTRAINT %I', expected.conname);
                    END IF;
                    EXECUTE format(
                        'ALTER TABLE tool_executions ADD CONSTRAINT %I %s',
                        expected.conname, expected.definition);
                ELSIF NOT actual.convalidated THEN
                    EXECUTE format(
                        'ALTER TABLE tool_executions VALIDATE CONSTRAINT %I', expected.conname);
                END IF;
            END LOOP;

            FOR actual IN
                SELECT candidate.conname
                FROM pg_constraint candidate
                WHERE candidate.conrelid = 'tool_executions'::regclass
                  AND candidate.contype = 'c'
                  AND candidate.conname IN (
                      'tool_executions_check',
                      'tool_executions_check1',
                      'tool_executions_check2',
                      'tool_executions_check3')
                  AND EXISTS (
                      SELECT 1
                      FROM pg_constraint legacy
                      WHERE legacy.conrelid = 'legacy_tool_execution_checks'::regclass
                        AND legacy.contype = 'c'
                        AND regexp_replace(
                                pg_get_constraintdef(candidate.oid, true),
                                '[[:space:]]+', '', 'g') =
                            regexp_replace(
                                pg_get_constraintdef(legacy.oid, true),
                                '[[:space:]]+', '', 'g'))
            LOOP
                EXECUTE format(
                    'ALTER TABLE tool_executions DROP CONSTRAINT %I', actual.conname);
            END LOOP;
        END
        $migration$;

        CREATE UNIQUE INDEX IF NOT EXISTS tool_executions_run_sequence_idx
            ON tool_executions (run_id, run_sequence);

        UPDATE messages
        SET run_sequence = 0
        WHERE run_id IS NOT NULL AND role = 'user' AND run_sequence IS NULL;

        WITH legacy_final_assistants AS (
            SELECT m.id, m.run_id
            FROM messages m
            INNER JOIN runs r ON r.id = m.run_id
            WHERE m.role = 'assistant'
              AND r.status = 'succeeded'
              AND NOT EXISTS (
                  SELECT 1
                  FROM messages other
                  WHERE other.run_id = m.run_id
                    AND other.role = 'assistant'
                    AND other.id <> m.id
              )
              AND m.run_sequence <= COALESCE((
                  SELECT MAX(te.run_sequence)
                  FROM tool_executions te
                  WHERE te.run_id = m.run_id
              ), -1)
        )
        UPDATE messages m
        SET run_sequence = COALESCE((
            SELECT MAX(te.run_sequence)
            FROM tool_executions te
            WHERE te.run_id = legacy.run_id
        ), 0) + 1
        FROM legacy_final_assistants legacy
        WHERE m.id = legacy.id;

        WITH unsequenced_assistants AS (
            SELECT m.id, m.run_id, m.created_at
            FROM messages m
            WHERE m.role = 'assistant' AND m.run_sequence IS NULL
        ),
        assistant_bases AS (
            SELECT candidates.run_id,
                   GREATEST(
                       COALESCE(MAX(te.run_sequence), 0),
                       COALESCE(MAX(existing.run_sequence), 0)
                   ) AS base_sequence
            FROM (SELECT DISTINCT run_id FROM unsequenced_assistants) candidates
            LEFT JOIN tool_executions te ON te.run_id = candidates.run_id
            LEFT JOIN messages existing
              ON existing.run_id = candidates.run_id
             AND existing.role = 'assistant'
             AND existing.run_sequence IS NOT NULL
            GROUP BY candidates.run_id
        ),
        assistant_sequences AS (
            SELECT candidate.id,
                   base.base_sequence + ROW_NUMBER() OVER (
                       PARTITION BY candidate.run_id
                       ORDER BY candidate.created_at, candidate.id
                   ) AS run_sequence
            FROM unsequenced_assistants candidate
            INNER JOIN assistant_bases base ON base.run_id = candidate.run_id
        )
        UPDATE messages m
        SET run_sequence = sequence.run_sequence
        FROM assistant_sequences sequence
        WHERE m.id = sequence.id;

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

        CREATE TABLE IF NOT EXISTS conversation_goal_ledger_updates (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            run_id uuid NOT NULL UNIQUE,
            revision bigint NOT NULL CHECK (revision > 0),
            status text NOT NULL CHECK (status IN ('pending', 'succeeded', 'failed')),
            isolated boolean NOT NULL,
            source_message_id uuid NOT NULL,
            source_message_created_at timestamp with time zone NOT NULL,
            provider_id uuid,
            provider_name text,
            provider_type text,
            provider_base_url text,
            provider_model text,
            provider_request_timeout_seconds integer,
            provider_configuration jsonb NOT NULL DEFAULT '{}'::jsonb,
            prompt_version integer NOT NULL CHECK (prompt_version > 0),
            schema_version integer NOT NULL CHECK (schema_version > 0),
            ledger jsonb,
            prompt_tokens integer,
            completion_tokens integer,
            total_tokens integer,
            error text,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            started_at timestamp with time zone NOT NULL,
            completed_at timestamp with time zone,
            CONSTRAINT conversation_goal_ledger_updates_conversation_fkey
                FOREIGN KEY (conversation_id, owner_user_id)
                REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE,
            CONSTRAINT conversation_goal_ledger_updates_run_fkey
                FOREIGN KEY (run_id, owner_user_id, conversation_id)
                REFERENCES runs (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            CONSTRAINT conversation_goal_ledger_updates_source_fkey
                FOREIGN KEY (source_message_id, owner_user_id, conversation_id)
                REFERENCES messages (id, owner_user_id, conversation_id) ON DELETE CASCADE,
            CONSTRAINT conversation_goal_ledger_updates_result_check CHECK (
                (status='pending' AND ledger IS NULL AND error IS NULL AND completed_at IS NULL)
                OR
                (status='succeeded' AND ledger IS NOT NULL AND error IS NULL
                 AND completed_at IS NOT NULL)
                OR
                (status='failed' AND ledger IS NULL AND error IS NOT NULL
                 AND completed_at IS NOT NULL)),
            UNIQUE (conversation_id, revision)
        );

        ALTER TABLE conversation_goal_ledger_updates ALTER COLUMN run_id DROP NOT NULL;
        ALTER TABLE conversation_goal_ledger_updates
            ADD COLUMN IF NOT EXISTS source_content_sha256 bytea;
        ALTER TABLE conversation_goal_ledger_updates
            DROP CONSTRAINT IF EXISTS conversation_goal_ledger_updates_run_id_key;
        CREATE INDEX IF NOT EXISTS conversation_goal_ledger_updates_run_idx
            ON conversation_goal_ledger_updates (run_id);
        ALTER TABLE conversation_goal_ledger_updates
            ADD COLUMN IF NOT EXISTS observation_cursor jsonb,
            ADD COLUMN IF NOT EXISTS base_revision bigint NOT NULL DEFAULT 0,
            ADD COLUMN IF NOT EXISTS evidence_version bigint NOT NULL DEFAULT 0,
            ADD COLUMN IF NOT EXISTS execution_scope_id uuid,
            ADD COLUMN IF NOT EXISTS base_progress_revision bigint NOT NULL DEFAULT 0,
            ADD COLUMN IF NOT EXISTS operations jsonb,
            ADD COLUMN IF NOT EXISTS rejected_proposals jsonb NOT NULL DEFAULT '[]'::jsonb;
        ALTER TABLE conversations
            ADD COLUMN IF NOT EXISTS goal_ledger_evidence_version bigint NOT NULL DEFAULT 0;
        ALTER TABLE messages
            ADD COLUMN IF NOT EXISTS goal_ledger_changed_at timestamp with time zone;
        ALTER TABLE tool_executions
            ADD COLUMN IF NOT EXISTS goal_ledger_changed_at timestamp with time zone;
        CREATE INDEX IF NOT EXISTS messages_goal_ledger_observation_idx
            ON messages (conversation_id, (COALESCE(goal_ledger_changed_at,created_at)), id)
            WHERE role IN ('user','assistant');
        DROP INDEX IF EXISTS tool_executions_goal_ledger_observation_idx;

        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS goal_evidence_fence timestamptz;
        UPDATE conversations c SET goal_evidence_fence=(SELECT max((gl.observation_cursor->>'At')::timestamptz)
            FROM conversation_goal_ledger_updates gl WHERE gl.conversation_id=c.id)
            WHERE goal_evidence_fence IS NULL;
        CREATE OR REPLACE FUNCTION goal_ledger_evidence_timestamp(
            owner_id uuid, target_conversation_id uuid, candidate timestamp with time zone)
        RETURNS timestamp with time zone LANGUAGE plpgsql AS $$
        DECLARE
            observed_through timestamp with time zone;
        BEGIN
            -- Observation takes FOR UPDATE: it must wait for every evidence writer
            -- to commit. KEY SHARE remains compatible with cancellation's ordinary
            -- conversation UPDATE, avoiding a tool-row/conversation lock inversion.
            PERFORM 1 FROM conversations
            WHERE id=target_conversation_id AND owner_user_id=owner_id FOR KEY SHARE;
            SELECT goal_evidence_fence INTO observed_through FROM conversations
            WHERE id=target_conversation_id AND owner_user_id=owner_id;
            -- Include pending snapshots: evidence arriving during generation must
            -- remain after that snapshot even when supplied timestamps are older.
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
        CREATE INDEX IF NOT EXISTS tool_executions_goal_ledger_changed_observation_idx
            ON tool_executions (conversation_id, (COALESCE(goal_ledger_changed_at,completed_at)), id)
            WHERE completed_at IS NOT NULL;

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
        CREATE OR REPLACE FUNCTION invalidate_edited_goal_ledger_evidence()
        RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE
            origin text := current_setting('harness.input_origin',true);
            receipt text := current_setting('harness.input_receipt',true);
            changed_count integer;
        BEGIN
            NEW.goal_ledger_changed_at=goal_ledger_evidence_timestamp(
                NEW.owner_user_id,NEW.conversation_id,clock_timestamp());
            PERFORM set_config('harness.input_origin','',true);
            PERFORM set_config('harness.input_receipt','',true);
            IF origin IN ('user_steering','internal_wake') AND length(receipt)>0
                AND starts_with(NEW.content,OLD.content) AND length(NEW.content)>length(OLD.content) THEN
                INSERT INTO conversation_input_appends(message_id,origin,receipt,start_offset,end_offset,content_sha256)
                VALUES(NEW.id,origin,receipt,char_length(OLD.content),char_length(NEW.content),
                    sha256(convert_to(substring(NEW.content FROM char_length(OLD.content)+1),'UTF8')));
            ELSE
                DELETE FROM conversation_input_appends WHERE message_id=NEW.id;
                UPDATE execution_scopes
                SET evidence_epoch=evidence_epoch+1,provider_continuation_id=NULL,
                    provider_continuation_fingerprint=NULL,active_compaction_id=NULL
                WHERE id=NEW.execution_scope_id AND owner_user_id=NEW.owner_user_id;
                WITH affected AS (
                    SELECT scope_id,id,jsonb_set(jsonb_set(payload,'{supportPending}','true'::jsonb),'{details}',
                        COALESCE((SELECT jsonb_agg(CASE
                            WHEN NOT COALESCE((detail->>'retracted')::boolean,FALSE)
                                AND NOT COALESCE((detail->>'supportPending')::boolean,FALSE)
                                AND detail @> jsonb_build_object('evidenceRefs',jsonb_build_array(NEW.id::text))
                            THEN jsonb_set(jsonb_set(detail,'{supportPending}','true'::jsonb),
                                '{revision}',to_jsonb((detail->>'revision')::bigint+1))
                            ELSE detail END ORDER BY ordinal)
                            FROM jsonb_array_elements(payload->'details') WITH ORDINALITY AS d(detail,ordinal)),
                            '[]'::jsonb)) AS corrected
                    FROM goal_nodes WHERE scope_id=NEW.execution_scope_id
                        AND (payload->>'origin'='imported'
                            OR payload @> jsonb_build_object('evidenceRefs',jsonb_build_array(NEW.id::text))
                            OR payload @> jsonb_build_object('intentEvidenceRefs',jsonb_build_array(NEW.id::text))
                            OR payload @> jsonb_build_object('details',jsonb_build_array(
                                jsonb_build_object('retracted',FALSE,'evidenceRefs',jsonb_build_array(NEW.id::text)))))
                ), changed AS (
                    UPDATE goal_nodes node SET payload=jsonb_set(affected.corrected,
                        '{revision}',to_jsonb((node.payload->>'revision')::bigint+1))
                    FROM affected WHERE node.scope_id=affected.scope_id AND node.id=affected.id
                        AND node.payload IS DISTINCT FROM affected.corrected
                    RETURNING node.scope_id,node.id,node.payload
                ) INSERT INTO goal_history(scope_id,goal_id,revision,payload)
                    SELECT scope_id,id,(payload->>'revision')::bigint,payload FROM changed;
                GET DIAGNOSTICS changed_count=ROW_COUNT;
                IF changed_count>0 THEN
                    UPDATE goal_ledgers SET semantic_revision=semantic_revision+1 WHERE scope_id=NEW.execution_scope_id;
                END IF;
            END IF;
            RETURN NEW;
        END;
        $$;
        DROP TRIGGER IF EXISTS messages_goal_ledger_edit ON messages;
        CREATE TRIGGER messages_goal_ledger_edit
            BEFORE UPDATE OF content ON messages FOR EACH ROW
            WHEN (OLD.content IS DISTINCT FROM NEW.content)
            EXECUTE FUNCTION invalidate_edited_goal_ledger_evidence();
        ALTER TABLE conversation_goal_ledger_updates
            DROP CONSTRAINT IF EXISTS conversation_goal_ledger_updates_provider_fkey;

        CREATE INDEX IF NOT EXISTS conversation_goal_ledger_updates_current_idx
            ON conversation_goal_ledger_updates
                (owner_user_id, conversation_id, status, isolated, revision DESC);
        -- The latest succeeded observation of a scope (GoalGuidanceStore, every guided turn).
        CREATE INDEX IF NOT EXISTS conversation_goal_ledger_updates_scope_succeeded_idx
            ON conversation_goal_ledger_updates (execution_scope_id, revision DESC)
            WHERE status='succeeded';

        DROP INDEX IF EXISTS tool_executions_owner_run_order_idx;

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

        ALTER TABLE conversation_compactions
            DROP CONSTRAINT IF EXISTS conversation_compactions_cutoff_kind_check;
        ALTER TABLE conversation_compactions
            ADD CONSTRAINT conversation_compactions_cutoff_kind_check
                CHECK (cutoff_kind IN ('ordinary_turn', 'run', 'provider_turn'));

        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS recent_content text
            CHECK (recent_content IS NULL OR char_length(recent_content) <= 100000);
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS is_context_reset boolean NOT NULL DEFAULT FALSE;
        DROP TRIGGER IF EXISTS conversation_compactions_success_immutable
            ON conversation_compactions;
        UPDATE conversation_compactions
        SET recent_content = ''
        WHERE status = 'succeeded' AND recent_content IS NULL;
        DO $$ BEGIN
            ALTER TABLE conversation_compactions
                ADD CONSTRAINT conversation_compactions_lifecycle_check CHECK (
                    (status = 'pending' AND completed_at IS NULL AND content IS NULL AND recent_content IS NULL
                        AND output_rendered_tokens IS NULL AND error IS NULL) OR
                    (status = 'succeeded' AND completed_at IS NOT NULL AND content IS NOT NULL AND recent_content IS NOT NULL
                        AND output_rendered_tokens IS NOT NULL AND error IS NULL) OR
                    (status = 'failed' AND completed_at IS NOT NULL AND content IS NULL AND recent_content IS NULL
                        AND output_rendered_tokens IS NULL AND error IS NOT NULL)
                );
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_id uuid;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_name text;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_type text;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_base_url text;
        ALTER TABLE conversation_compactions ALTER COLUMN provider_base_url DROP NOT NULL;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_model text;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_configuration jsonb DEFAULT '{}'::jsonb;
        ALTER TABLE conversation_compactions ALTER COLUMN provider_configuration DROP NOT NULL;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS provider_request_timeout_seconds integer;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS context_tokens_before bigint
            CHECK (context_tokens_before IS NULL OR context_tokens_before >= 0);
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS context_tokens_after bigint
            CHECK (context_tokens_after IS NULL OR context_tokens_after >= 0);
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS context_maximum_tokens bigint
            CHECK (context_maximum_tokens IS NULL OR context_maximum_tokens > 0);
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS protected_suffix_rendered_tokens bigint
            CHECK (protected_suffix_rendered_tokens IS NULL OR protected_suffix_rendered_tokens >= 0);
        DO $$ BEGIN
            ALTER TABLE conversation_compactions
                ADD CONSTRAINT conversation_compactions_context_reduction_check CHECK (
                    context_tokens_after IS NULL OR
                    (context_tokens_before IS NOT NULL AND context_tokens_after < context_tokens_before));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        ALTER TABLE conversation_compactions ADD COLUMN IF NOT EXISTS context_usage_unit text
            NOT NULL DEFAULT 'tokens'
            CHECK (context_usage_unit IN ('tokens', 'utf8_bytes'));
        -- Historical snapshots survive removal of their live provider configuration.
        ALTER TABLE conversation_compactions
            DROP CONSTRAINT IF EXISTS conversation_compactions_provider_fkey;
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
                SELECT default_chat_provider_id INTO NEW.provider_id
                FROM provider_defaults WHERE owner_user_id = NEW.owner_user_id;
            END IF;
            IF NEW.selected_model IS NULL THEN
                SELECT model INTO NEW.selected_model
                FROM providers
                WHERE id = NEW.provider_id AND owner_user_id = NEW.owner_user_id;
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
                INNER JOIN providers p ON p.id = c.provider_id AND p.owner_user_id = c.owner_user_id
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
                INNER JOIN providers p ON p.id = COALESCE(d.default_compaction_provider_id, d.default_chat_provider_id)
                                      AND p.owner_user_id = d.owner_user_id
                WHERE d.owner_user_id = NEW.owner_user_id;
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

        DROP INDEX IF EXISTS conversations_active_compaction_idx;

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
            timeout_seconds integer NOT NULL DEFAULT 3600
                CHECK (timeout_seconds = -1 OR timeout_seconds BETWEEN 1 AND 604800),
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
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS timeout_policy text;
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS timeout_seconds integer;
        ALTER TABLE exec_jobs ADD COLUMN IF NOT EXISTS steer_on_complete boolean;
        UPDATE exec_jobs SET timeout_policy = 'default' WHERE timeout_policy IS NULL;
        UPDATE exec_jobs
        SET timeout_seconds = COALESCE(
            (SELECT background_exec_timeout_seconds
             FROM runtime_settings
             WHERE singleton = TRUE),
            @default_background_exec_timeout_seconds)
        WHERE timeout_seconds IS NULL;
        ALTER TABLE exec_jobs ALTER COLUMN timeout_policy SET DEFAULT 'default';
        ALTER TABLE exec_jobs ALTER COLUMN timeout_policy SET NOT NULL;
        ALTER TABLE exec_jobs ALTER COLUMN timeout_seconds SET DEFAULT 3600;
        ALTER TABLE exec_jobs ALTER COLUMN timeout_seconds SET NOT NULL;
        UPDATE exec_jobs SET steer_on_complete = false WHERE steer_on_complete IS NULL;
        ALTER TABLE exec_jobs ALTER COLUMN steer_on_complete SET DEFAULT false;
        ALTER TABLE exec_jobs ALTER COLUMN steer_on_complete SET NOT NULL;
        ALTER TABLE exec_jobs DROP CONSTRAINT IF EXISTS exec_jobs_timeout_policy_check;
        ALTER TABLE exec_jobs ADD CONSTRAINT exec_jobs_timeout_policy_check
            CHECK (timeout_policy IN ('default', 'override', 'unlimited'));
        ALTER TABLE exec_jobs DROP CONSTRAINT IF EXISTS exec_jobs_timeout_seconds_check;
        ALTER TABLE exec_jobs ADD CONSTRAINT exec_jobs_timeout_seconds_check
            CHECK ((timeout_policy = 'unlimited' AND timeout_seconds = -1)
                OR (timeout_policy IN ('default', 'override')
                    AND timeout_seconds BETWEEN 1 AND 604800));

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
            cursor_path text,
            provider_calls integer NOT NULL DEFAULT 0 CHECK (provider_calls BETWEEN 0 AND 6),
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
            CHECK (cursor_path IS NULL OR (cursor_path = btrim(cursor_path)
                AND char_length(cursor_path) BETWEEN 1 AND 500)),
            CHECK ((status = 'processing') = (locked_at IS NOT NULL)),
            CHECK ((status = 'processing') = (lease_id IS NOT NULL)),
            CHECK ((status IN ('succeeded', 'failed')) = (completed_at IS NOT NULL)),
            CHECK (updated_at >= created_at)
        );

        DROP INDEX IF EXISTS memory_maintenance_runs_active_idx;
        CREATE INDEX IF NOT EXISTS memory_maintenance_runs_claim_idx
            ON memory_maintenance_runs (available_at, created_at, id)
            WHERE status = 'pending';
        CREATE INDEX IF NOT EXISTS memory_maintenance_runs_status_idx
            ON memory_maintenance_runs (owner_user_id, agent_id, kind, created_at DESC, id DESC);
        -- The claim's expired-lease branch (the pending branch uses memory_maintenance_runs_claim_idx).
        CREATE INDEX IF NOT EXISTS memory_maintenance_runs_lease_idx
            ON memory_maintenance_runs (locked_at) WHERE status = 'processing';

        CREATE TABLE IF NOT EXISTS memory_dream_receipts (
            source_message_id uuid PRIMARY KEY REFERENCES messages (id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            maintenance_run_id uuid NOT NULL,
            outcome text NOT NULL CHECK (outcome IN ('processed','unprocessable')),
            content_hash bytea NOT NULL CHECK (octet_length(content_hash) = 32),
            projection_version integer NOT NULL DEFAULT 2 CHECK (projection_version >= 1),
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (agent_id, owner_user_id)
                REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (maintenance_run_id, owner_user_id, agent_id)
                REFERENCES memory_maintenance_runs (id, owner_user_id, agent_id) ON DELETE CASCADE
        );

        ALTER TABLE memory_dream_receipts ADD COLUMN IF NOT EXISTS content_hash bytea;
        ALTER TABLE memory_dream_receipts
            ADD COLUMN IF NOT EXISTS projection_version integer NOT NULL DEFAULT 1;
        UPDATE memory_dream_receipts receipt
        SET content_hash = COALESCE(memory.content_hash,
            sha256(convert_to(message.content, 'UTF8')))
        FROM messages message
        LEFT JOIN agent_memories memory ON memory.source_message_id = message.id
        WHERE receipt.source_message_id = message.id
          AND receipt.content_hash IS NULL;
        -- A legacy receipt for a newly attachment-bearing message did not observe
        -- the attachment projection. Re-dream it instead of certifying stale evidence.
        DELETE FROM memory_dream_receipts WHERE content_hash IS NULL;
        ALTER TABLE memory_dream_receipts ALTER COLUMN content_hash SET NOT NULL;
        DO $$ BEGIN
            ALTER TABLE memory_dream_receipts ADD CONSTRAINT memory_dream_receipts_content_hash_check
                CHECK (octet_length(content_hash) = 32);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE memory_dream_receipts
                ADD CONSTRAINT memory_dream_receipts_projection_version_check
                CHECK (projection_version >= 1);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

        -- Bind legacy dreamed candidates to their one unambiguous receipt
        -- generation. Candidates whose evidence no longer exists stay auditable
        -- but can never certify cleanup.
        UPDATE memory_write_candidates candidate
        SET dream_maintenance_run_id = resolved.maintenance_run_id
        FROM (
            SELECT candidate_source.id,
                   (array_agg(DISTINCT receipt.maintenance_run_id))[1] AS maintenance_run_id
            FROM memory_write_candidates candidate_source
            JOIN memory_dream_receipts receipt
              ON receipt.source_message_id = ANY(candidate_source.evidence_message_ids)
            WHERE candidate_source.origin = 'dream'
              AND candidate_source.dream_maintenance_run_id IS NULL
            GROUP BY candidate_source.id
            HAVING count(DISTINCT receipt.maintenance_run_id) = 1
               AND count(DISTINCT receipt.source_message_id)
                   = cardinality(candidate_source.evidence_message_ids)
        ) resolved
        WHERE candidate.id = resolved.id;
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

        -- Dreaming is a durable, conversation-scoped three-stage pipeline. Legacy
        -- receipts are retained as stage-one evidence and are lazily grouped into
        -- provider-sized pages when their second stage becomes due.
        CREATE UNIQUE INDEX IF NOT EXISTS conversations_id_owner_agent_idx
            ON conversations (id, owner_user_id, agent_id);
        ALTER TABLE memory_maintenance_runs ADD COLUMN IF NOT EXISTS conversation_id uuid;
        DROP INDEX IF EXISTS memory_maintenance_runs_active_idx;
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid='memory_maintenance_runs'::regclass
                  AND conname='memory_maintenance_runs_provider_calls_check'
                  AND pg_get_constraintdef(oid)='CHECK ((provider_calls >= 0))') THEN
                ALTER TABLE memory_maintenance_runs
                    DROP CONSTRAINT IF EXISTS memory_maintenance_runs_provider_calls_check;
                ALTER TABLE memory_maintenance_runs
                    ADD CONSTRAINT memory_maintenance_runs_provider_calls_check
                    CHECK (provider_calls >= 0);
            END IF;
        END
        $migration$;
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
        -- Message age, not conversation idleness, now admits transcript evidence.
        ALTER TABLE memory_maintenance_runs
            DROP CONSTRAINT IF EXISTS memory_maintenance_runs_dream_idle_tail_check;
        ALTER TABLE memory_maintenance_runs DROP COLUMN IF EXISTS dream_idle_tail_eligible;
        UPDATE memory_maintenance_runs
        SET status='succeeded', completed_at=clock_timestamp(), locked_at=NULL,
            lease_id=NULL, updated_at=clock_timestamp()
        WHERE kind='dream' AND conversation_id IS NULL
          AND status IN ('pending', 'processing');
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

        ALTER TABLE agent_memory_wiki_pages ADD COLUMN IF NOT EXISTS revision bigint;
        -- A prior startup may have been interrupted between adding and filling
        -- the nullable column. Repair null or duplicate values above both the
        -- durable state cursor and every retained page revision; moving a page
        -- forward is conservative with respect to an already-frozen snapshot.
        WITH ranked AS (
            SELECT id, owner_user_id, agent_id, revision,
                   row_number() OVER (
                       PARTITION BY owner_user_id, agent_id, revision
                       ORDER BY updated_at, path, id) AS duplicate_ordinal
            FROM agent_memory_wiki_pages
        ), repair AS (
            SELECT ranked.id, ranked.owner_user_id, ranked.agent_id
            FROM ranked
            WHERE ranked.revision IS NULL OR ranked.duplicate_ordinal > 1
        ), bases AS (
            SELECT repair.owner_user_id, repair.agent_id,
                   GREATEST(state.current_revision,
                       COALESCE(max(page.revision), 0)) AS base_revision
            FROM repair
            JOIN agent_memory_wiki_state state
              ON state.owner_user_id=repair.owner_user_id
             AND state.agent_id=repair.agent_id
            LEFT JOIN agent_memory_wiki_pages page
              ON page.owner_user_id=repair.owner_user_id
             AND page.agent_id=repair.agent_id
            GROUP BY repair.owner_user_id, repair.agent_id, state.current_revision
        ), numbered AS (
            SELECT repair.id,
                   bases.base_revision + row_number() OVER (
                       PARTITION BY repair.owner_user_id, repair.agent_id
                       ORDER BY page.updated_at, page.path, page.id) AS revision
            FROM repair
            JOIN bases USING (owner_user_id, agent_id)
            JOIN agent_memory_wiki_pages page ON page.id=repair.id
        )
        UPDATE agent_memory_wiki_pages page
        SET revision=numbered.revision
        FROM numbered
        WHERE page.id=numbered.id;
        UPDATE agent_memory_wiki_state state
        SET current_revision=GREATEST(state.current_revision, observed.maximum_revision),
            updated_at=clock_timestamp()
        FROM (
            SELECT owner_user_id, agent_id, COALESCE(max(revision), 0) AS maximum_revision
            FROM agent_memory_wiki_pages
            GROUP BY owner_user_id, agent_id
        ) observed
        WHERE state.owner_user_id=observed.owner_user_id
          AND state.agent_id=observed.agent_id;
        ALTER TABLE agent_memory_wiki_pages ALTER COLUMN revision SET NOT NULL;
        ALTER TABLE agent_memory_wiki_pages ALTER COLUMN revision SET DEFAULT 0;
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
        CREATE INDEX IF NOT EXISTS agent_memory_wiki_pages_scope_revision_idx
            ON agent_memory_wiki_pages (owner_user_id, agent_id, revision, id);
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
        -- Only legacy rows still have no target revision. Capture their old
        -- end-of-scan marker before assigning the migrated snapshot revision;
        -- later budget-ended runs deliberately remain incomplete across restarts.
        UPDATE memory_maintenance_runs
        SET consolidation_complete=(cursor_path IS NULL)
        WHERE kind='consolidate' AND status='succeeded'
          AND target_revision IS NULL;
        UPDATE memory_maintenance_runs run
        SET target_revision=state.current_revision,
            target_page_count=(SELECT count(*) FROM agent_memory_wiki_pages page
                WHERE page.owner_user_id=run.owner_user_id
                  AND page.agent_id=run.agent_id)
        FROM agent_memory_wiki_state state
        WHERE run.kind='consolidate' AND run.target_revision IS NULL
          AND state.owner_user_id=run.owner_user_id
          AND state.agent_id=run.agent_id;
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
        ALTER TABLE memory_maintenance_runs
            DROP CONSTRAINT IF EXISTS memory_maintenance_runs_consolidation_shape_check;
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
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='memory_dream_pages'::regclass
                  AND conname='memory_dream_pages_stage_state_check') THEN
                ALTER TABLE memory_dream_pages
                    ADD CONSTRAINT memory_dream_pages_stage_state_check CHECK (
                        (current_stage=1 AND stage_one_completed_at IS NULL
                            AND stage_two_completed_at IS NULL
                            AND stage_three_completed_at IS NULL)
                        OR (current_stage=2 AND stage_one_completed_at IS NOT NULL
                            AND stage_two_completed_at IS NULL
                            AND stage_three_completed_at IS NULL)
                        OR (current_stage=3 AND stage_one_completed_at IS NOT NULL
                            AND stage_two_completed_at IS NOT NULL));
            END IF;
        END
        $migration$;
        -- A chunk whose decision stayed invalid is halved for bounded retries.
        ALTER TABLE memory_dream_pages ADD COLUMN IF NOT EXISTS stage_chunk_limit integer;
        DO $$ BEGIN
            ALTER TABLE memory_dream_pages ADD CONSTRAINT memory_dream_pages_stage_chunk_limit_check
                CHECK (stage_chunk_limit IS NULL OR stage_chunk_limit > 0);
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        -- A rejected range is tagged by stage so rolling back to an older image
        -- may leave metadata behind without constraining its stage/cursor writes.
        -- New code ignores stale tags and clears them on its next progress write.
        ALTER TABLE memory_dream_pages ADD COLUMN IF NOT EXISTS stage_retry_stage smallint;
        ALTER TABLE memory_dream_pages ADD COLUMN IF NOT EXISTS stage_retry_until_item integer;
        DO $$ BEGIN
            ALTER TABLE memory_dream_pages ADD CONSTRAINT memory_dream_pages_stage_retry_check
                CHECK ((stage_retry_stage IS NULL) = (stage_retry_until_item IS NULL)
                    AND (stage_retry_stage IS NULL
                        OR (stage_retry_stage BETWEEN 1 AND 3 AND stage_retry_until_item > 0)));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        CREATE INDEX IF NOT EXISTS memory_dream_pages_due_idx
            ON memory_dream_pages (available_at, created_at, id)
            WHERE stage_three_completed_at IS NULL;
        CREATE INDEX IF NOT EXISTS memory_dream_pages_scope_idx
            ON memory_dream_pages (
                owner_user_id, agent_id, conversation_id, created_at, id);
        CREATE INDEX IF NOT EXISTS memory_dream_pages_conversation_due_idx
            ON memory_dream_pages (
                owner_user_id, conversation_id, available_at, created_at, id)
            WHERE stage_three_completed_at IS NULL;

        CREATE TABLE IF NOT EXISTS memory_dream_page_messages (
            page_id uuid NOT NULL REFERENCES memory_dream_pages (id) ON DELETE CASCADE,
            ordinal integer NOT NULL CHECK (ordinal >= 0),
            source_message_id uuid NOT NULL REFERENCES messages (id) ON DELETE CASCADE,
            PRIMARY KEY (page_id, ordinal),
            UNIQUE (page_id, source_message_id),
            UNIQUE (source_message_id)
        );
        -- UNIQUE (source_message_id) already supplies the source lookup used by
        -- scheduling and invalidation; do not maintain a duplicate index.
        DROP INDEX IF EXISTS memory_dream_page_messages_source_idx;

        ALTER TABLE memory_dream_receipts
            ADD COLUMN IF NOT EXISTS stage smallint NOT NULL DEFAULT 1;
        ALTER TABLE memory_dream_receipts ADD COLUMN IF NOT EXISTS page_id uuid;
        -- The old implementation could mark an oversized message without ever
        -- presenting it to the model. Deterministic segmentation now makes those
        -- messages ordinary stage-one work instead of treating the skip as evidence.
        DELETE FROM memory_dream_receipts WHERE outcome='skipped_oversized';
        DO $migration$
        BEGIN
            -- 'unprocessable' records a single message the model reviewed but could
            -- not decide validly. It never certifies semantic-index retirement.
            IF EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='memory_dream_receipts'::regclass
                  AND conname='memory_dream_receipts_outcome_check'
                  AND pg_get_constraintdef(oid) NOT ILIKE '%unprocessable%') THEN
                ALTER TABLE memory_dream_receipts
                    DROP CONSTRAINT memory_dream_receipts_outcome_check;
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='memory_dream_receipts'::regclass
                  AND conname='memory_dream_receipts_outcome_check') THEN
                ALTER TABLE memory_dream_receipts
                    ADD CONSTRAINT memory_dream_receipts_outcome_check
                    CHECK (outcome IN ('processed','unprocessable'));
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1
                FROM pg_constraint constraint_record
                JOIN pg_attribute source_column
                  ON source_column.attrelid=constraint_record.conrelid
                 AND source_column.attnum=constraint_record.conkey[1]
                JOIN pg_attribute stage_column
                  ON stage_column.attrelid=constraint_record.conrelid
                 AND stage_column.attnum=constraint_record.conkey[2]
                WHERE constraint_record.conrelid='memory_dream_receipts'::regclass
                  AND constraint_record.contype='p'
                  AND cardinality(constraint_record.conkey)=2
                  AND source_column.attname='source_message_id'
                  AND stage_column.attname='stage') THEN
                ALTER TABLE memory_dream_receipts
                    DROP CONSTRAINT IF EXISTS memory_dream_receipts_pkey;
                ALTER TABLE memory_dream_receipts
                    ADD CONSTRAINT memory_dream_receipts_pkey
                    PRIMARY KEY (source_message_id, stage);
            END IF;
        END
        $migration$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid='memory_dream_receipts'::regclass
                  AND conname='memory_dream_receipts_stage_check') THEN
                ALTER TABLE memory_dream_receipts
                    ADD CONSTRAINT memory_dream_receipts_stage_check
                    CHECK (stage BETWEEN 1 AND 3);
            END IF;
        END
        $migration$;
        -- The scoped and membership foreign keys below both imply page
        -- existence, so an additional page-only foreign key is redundant.
        ALTER TABLE memory_dream_receipts
            DROP CONSTRAINT IF EXISTS memory_dream_receipts_page_fkey;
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
        DO $migration$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='memory_dream_receipts'::regclass
                  AND conname='memory_dream_receipts_stage_page_check') THEN
                ALTER TABLE memory_dream_receipts
                    ADD CONSTRAINT memory_dream_receipts_stage_page_check
                    CHECK (stage=1 OR page_id IS NOT NULL);
            END IF;
        END
        $migration$;
        CREATE INDEX IF NOT EXISTS memory_dream_receipts_stage_scope_idx
            ON memory_dream_receipts (
                owner_user_id, agent_id, stage, created_at, source_message_id);
        -- The run FKs' actions (run retention, conversation and agent deletion cascades) and the
        -- retention predicate look receipts and candidates up by run.
        CREATE INDEX IF NOT EXISTS memory_dream_receipts_run_idx
            ON memory_dream_receipts (maintenance_run_id);

        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS dream_page_id uuid;
        ALTER TABLE memory_write_candidates ADD COLUMN IF NOT EXISTS dream_stage smallint;
        DO $$ BEGIN
            ALTER TABLE memory_write_candidates
                ADD CONSTRAINT memory_write_candidates_dream_page_fkey
                FOREIGN KEY (dream_page_id) REFERENCES memory_dream_pages (id) ON DELETE SET NULL;
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid='memory_write_candidates'::regclass
                  AND conname='memory_write_candidates_dream_stage_check') THEN
                ALTER TABLE memory_write_candidates
                    ADD CONSTRAINT memory_write_candidates_dream_stage_check CHECK (
                        (origin='explicit' AND dream_stage IS NULL AND dream_page_id IS NULL)
                        OR (origin='dream' AND (dream_stage IS NULL OR dream_stage BETWEEN 1 AND 3)));
            END IF;
        END
        $migration$;
        CREATE INDEX IF NOT EXISTS memory_write_candidates_dream_page_idx
            ON memory_write_candidates (dream_page_id, dream_stage, updated_at)
            WHERE origin='dream' AND dream_page_id IS NOT NULL;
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
            IF TG_OP='UPDATE' THEN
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
        ALTER TABLE memory_index_retirements ADD COLUMN IF NOT EXISTS memory_id uuid;
        -- Early builds did not retain the neutral memory ID. It cannot be
        -- reconstructed after its vector row is gone, so give those legacy
        -- tombstones a stable replacement while preserving all canonical data.
        UPDATE memory_index_retirements SET memory_id=source_message_id
        WHERE memory_id IS NULL;
        ALTER TABLE memory_index_retirements ALTER COLUMN memory_id SET NOT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS memory_index_retirements_memory_id_idx
            ON memory_index_retirements (memory_id);
        CREATE INDEX IF NOT EXISTS memory_index_retirements_scope_idx
            ON memory_index_retirements (owner_user_id, agent_id, retired_at, source_message_id);

        {{ChannelRouteSchema.OwnerConversionSql}}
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

        ALTER TABLE channel_accounts
            ADD COLUMN IF NOT EXISTS voice_follow_target_user_id text;
        DO $$ BEGIN
            ALTER TABLE channel_accounts
                ADD CONSTRAINT channel_accounts_voice_follow_target_user_id_check CHECK (
                    voice_follow_target_user_id IS NULL OR (
                        voice_follow_target_user_id = btrim(voice_follow_target_user_id)
                        AND char_length(voice_follow_target_user_id) BETWEEN 1 AND 500));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;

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
            ADD COLUMN IF NOT EXISTS routing_mode text NOT NULL DEFAULT 'single';
        DO $$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_routing_mode_check
                CHECK (routing_mode IN ('single', 'subconversation'));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS channel_mode text NOT NULL DEFAULT 'text';
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS require_agent_name boolean NOT NULL DEFAULT FALSE;
        -- Multi-user channels (docs/channels.md#multi-user-channels): group bindings only.
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS multi_user boolean NOT NULL DEFAULT FALSE;
        DO $$ BEGIN
            ALTER TABLE channel_bindings
                ADD CONSTRAINT channel_bindings_multi_user_group_check CHECK (
                    NOT multi_user OR conversation_kind = 'group');
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS show_thinking boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE channel_bindings
            ADD COLUMN IF NOT EXISTS show_token_usage boolean NOT NULL DEFAULT TRUE;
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
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_channel_mode_check
                CHECK (channel_mode IN ('text', 'voice'));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        DO $$ BEGIN
            ALTER TABLE channel_bindings
                ADD CONSTRAINT channel_bindings_require_agent_name_voice_check CHECK (
                    NOT require_agent_name OR channel_mode = 'voice');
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
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS channel_mode text NOT NULL DEFAULT 'text';
        DO $$ BEGIN
            ALTER TABLE channel_inbound_events
                ADD CONSTRAINT channel_inbound_events_channel_mode_check CHECK (
                    channel_mode IN ('text', 'voice'));
        EXCEPTION WHEN duplicate_object THEN NULL; END $$;
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS command_name text;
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
        -- (ChannelSenderLabel.MaximumLabelLength): the earlier 64-character bound is widened once.
        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='channel_inbound_events'::regclass
                  AND conname='channel_inbound_events_sender_label_check'
                  AND pg_get_constraintdef(oid) LIKE '%<= 64)%') THEN
                ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_sender_label_check;
            END IF;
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
        -- name followed by the username when the two differ, so the earlier 64-character bound
        -- is widened once to ChannelSenderLabel.MaximumLabelLength.
        ALTER TABLE channel_inbound_events
            ADD COLUMN IF NOT EXISTS native_reply_user_name text;
        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='channel_inbound_events'::regclass
                  AND conname='channel_inbound_events_reply_names_check'
                  AND pg_get_constraintdef(oid) LIKE '%<= 64)%') THEN
                ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_reply_names_check;
            END IF;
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
        ALTER TABLE channel_inbound_events
            DROP CONSTRAINT IF EXISTS channel_inbound_events_native_metadata_check;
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
            attachments jsonb NOT NULL DEFAULT '[]'::jsonb CHECK (
                jsonb_typeof(attachments)='array'
                AND jsonb_array_length(attachments) <= 8
                AND octet_length(attachments::text) <= 65536),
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

        ALTER TABLE channel_message_mutations
            ADD COLUMN IF NOT EXISTS attachments jsonb NOT NULL DEFAULT '[]'::jsonb;
        ALTER TABLE channel_message_mutations
            DROP CONSTRAINT IF EXISTS channel_message_mutations_attachments_check;
        ALTER TABLE channel_message_mutations
            ADD CONSTRAINT channel_message_mutations_attachments_check CHECK (
                jsonb_typeof(attachments)='array'
                AND jsonb_array_length(attachments) <= 8
                AND octet_length(attachments::text) <= 65536
                AND (kind='edit' OR jsonb_array_length(attachments)=0));

        CREATE INDEX IF NOT EXISTS channel_message_mutations_source_idx
            ON channel_message_mutations (source_event_id, created_at, id)
            WHERE source_event_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS channel_message_mutations_cleanup_idx
            ON channel_message_mutations (created_at, id)
            WHERE status IN ('applied','ignored');

        -- A queued row means Core has committed the exact plaintext that should
        -- cross the adapter boundary. "indeterminate" is deliberately terminal:
        -- Only a provider persistence receipt permits terminal "sent" status;
        -- a local write or an acknowledgement timeout is not delivery proof.
        CREATE TABLE IF NOT EXISTS channel_outbox (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            account_id uuid NOT NULL,
            source_event_id uuid NOT NULL UNIQUE
                REFERENCES channel_inbound_events (id) ON DELETE CASCADE,
            source_run_id uuid REFERENCES runs (id) ON DELETE CASCADE,
            source_message_id uuid REFERENCES messages (id) ON DELETE SET NULL,
            source_run_sequence integer CHECK (
                source_run_sequence IS NULL OR source_run_sequence >= 0),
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
            CHECK (updated_at >= created_at)
        );

        -- Earlier channel-prep builds coupled group/direct topology to Discord-like
        -- scope semantics. Scope is provider-native and optional in Core; adapters
        -- validate their own requirements (Cloak groups still require a server ID).
        ALTER TABLE channel_outbox
            DROP CONSTRAINT IF EXISTS channel_outbox_check;
        ALTER TABLE channel_outbox
            ADD COLUMN IF NOT EXISTS external_message_id text;
        ALTER TABLE channel_outbox
            DROP CONSTRAINT IF EXISTS channel_outbox_status_check;
        ALTER TABLE channel_outbox
            ADD CONSTRAINT channel_outbox_status_check CHECK (
                status IN ('queued', 'sending', 'sent', 'indeterminate', 'rejected', 'failed'));
        ALTER TABLE channel_outbox
            DROP CONSTRAINT IF EXISTS channel_outbox_external_message_id_check;
        ALTER TABLE channel_outbox
            ADD CONSTRAINT channel_outbox_external_message_id_check CHECK (
                external_message_id IS NULL OR char_length(external_message_id) BETWEEN 1 AND 500);
        ALTER TABLE channel_outbox
            ADD COLUMN IF NOT EXISTS source_message_id uuid REFERENCES messages (id)
                ON DELETE SET NULL;
        ALTER TABLE channel_outbox
            ADD COLUMN IF NOT EXISTS source_run_id uuid REFERENCES runs (id)
                ON DELETE CASCADE;
        ALTER TABLE channel_outbox
            ADD COLUMN IF NOT EXISTS source_run_sequence integer;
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
        ALTER TABLE channel_outbox
            DROP CONSTRAINT IF EXISTS channel_outbox_topology_check;
        ALTER TABLE channel_outbox
            ADD CONSTRAINT channel_outbox_topology_check CHECK (
                (conversation_kind = 'group' AND native_target_user_id IS NULL)
                OR (conversation_kind = 'direct'
                    AND native_target_user_id IS NOT NULL));

        UPDATE channel_outbox o
        SET source_run_id=e.run_id
        FROM channel_inbound_events e
        WHERE e.id=o.source_event_id
          AND e.kind='message' AND e.status='admitted'
          AND e.run_id IS NOT NULL
          AND o.source_run_id IS NULL;

        UPDATE channel_outbox o
        SET source_run_sequence=m.run_sequence
        FROM messages m
        WHERE m.id=o.source_message_id
          AND m.run_id=o.source_run_id
          AND o.source_run_sequence IS NULL;

        ALTER TABLE channel_outbox
            DROP CONSTRAINT IF EXISTS channel_outbox_source_run_sequence_check;
        ALTER TABLE channel_outbox
            ADD CONSTRAINT channel_outbox_source_run_sequence_check CHECK (
                (source_run_sequence IS NULL OR source_run_sequence >= 0)
                AND (source_run_sequence IS NULL OR source_run_id IS NOT NULL)
                AND (source_message_id IS NULL
                     OR source_run_sequence IS NOT NULL));

        ALTER TABLE channel_outbox
            DROP CONSTRAINT IF EXISTS channel_outbox_source_event_id_key;
        -- One reply per event; a run's origin event also carries its MCP requests for input.
        CREATE UNIQUE INDEX IF NOT EXISTS channel_outbox_source_event_reply_idx
            ON channel_outbox (source_event_id)
            WHERE source_run_id IS NULL AND source_elicitation_id IS NULL;
        DROP INDEX IF EXISTS channel_outbox_source_event_notice_idx;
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
        DROP INDEX IF EXISTS channel_outbox_source_run_idx;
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
            source_event_id uuid NOT NULL UNIQUE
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

        ALTER TABLE channel_voice_outbox
            ADD COLUMN IF NOT EXISTS source_run_id uuid REFERENCES runs (id)
                ON DELETE CASCADE;
        -- Immutable lineage copied from the source event at insert (ChannelRouteSchema). The
        -- binding is a soft reference: closing it fences a queued reply, it does not erase the row.
        ALTER TABLE channel_voice_outbox ADD COLUMN IF NOT EXISTS route_generation bigint;
        ALTER TABLE channel_voice_outbox ADD COLUMN IF NOT EXISTS connection_generation bigint;
        UPDATE channel_voice_outbox o
        SET source_run_id=e.run_id
        FROM channel_inbound_events e
        WHERE e.id=o.source_event_id
          AND e.run_id IS NOT NULL
          AND o.source_run_id IS NULL;
        ALTER TABLE channel_voice_outbox
            DROP CONSTRAINT IF EXISTS channel_voice_outbox_source_event_id_key;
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

        ALTER TABLE channel_delivery_attempts
            DROP CONSTRAINT IF EXISTS channel_delivery_attempts_outcome_check;
        ALTER TABLE channel_delivery_attempts
            ADD CONSTRAINT channel_delivery_attempts_outcome_check CHECK (
                outcome IN ('sending', 'sent', 'retryable', 'indeterminate', 'rejected', 'failed'));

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
            occurred_at timestamp with time zone,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (account_id) REFERENCES channel_accounts (id),
            UNIQUE (account_id, event_key),
            CHECK (updated_at >= created_at)
        );
        UPDATE channel_topology_events
        SET occurred_at=created_at
        WHERE occurred_at IS NULL;
        ALTER TABLE channel_topology_events
            ALTER COLUMN occurred_at SET NOT NULL;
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

        -- Match the existing 25 MiB visual file contract for both media_view and
        -- on-demand Cloak captures. Upgrade only the known prior size constraint;
        -- an independently configured constraint is not silently replaced.
        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint
                       WHERE conrelid='tool_media_previews'::regclass
                         AND conname='tool_media_previews_content_check'
                         AND pg_get_constraintdef(oid) =
                             'CHECK (((octet_length(content) >= 1) AND (octet_length(content) <= 10485760)))') THEN
                ALTER TABLE tool_media_previews DROP CONSTRAINT tool_media_previews_content_check;
                ALTER TABLE tool_media_previews ADD CONSTRAINT tool_media_previews_content_check
                    CHECK (octet_length(content) BETWEEN 1 AND 26214400);
            END IF;
        END $$;

        DO $$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint
                       WHERE conrelid='tool_media_previews'::regclass
                         AND conname='tool_media_previews_media_type_check'
                         AND pg_get_constraintdef(oid) =
                             $legacy_preview_types$CHECK ((media_type = ANY (ARRAY['image/png'::text, 'image/jpeg'::text, 'image/webp'::text, 'video/mp4'::text, 'video/x-matroska'::text])))$legacy_preview_types$) THEN
                ALTER TABLE tool_media_previews DROP CONSTRAINT tool_media_previews_media_type_check;
                ALTER TABLE tool_media_previews ADD CONSTRAINT tool_media_previews_media_type_check
                    CHECK (media_type IN ('image/png', 'image/jpeg', 'image/webp',
                        'video/mp4', 'video/x-matroska', 'audio/wav'));
            END IF;
        END $$;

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
        -- runbook has those dealt with first (deploy/kubernetes/README.md). Compare parser-owned expressions, not guessed deparser text: only a known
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
        ALTER TABLE message_attachments
            ADD COLUMN IF NOT EXISTS kind text NOT NULL DEFAULT 'file';
        UPDATE message_attachments
        SET kind = CASE
            WHEN lower(split_part(media_type, ';', 1)) LIKE 'image/%'
                 AND lower(split_part(media_type, ';', 1)) <> 'image/svg+xml' THEN 'image'
            WHEN lower(split_part(media_type, ';', 1)) LIKE 'video/%' THEN 'video'
            WHEN lower(split_part(media_type, ';', 1)) LIKE 'audio/%' THEN 'audio'
            ELSE 'file'
        END
        WHERE kind = 'file' AND media_type IS NOT NULL
          AND ((lower(split_part(media_type, ';', 1)) LIKE 'image/%'
                AND lower(split_part(media_type, ';', 1)) <> 'image/svg+xml')
               OR lower(split_part(media_type, ';', 1)) LIKE 'video/%'
               OR lower(split_part(media_type, ';', 1)) LIKE 'audio/%');
        DO $migration$
        BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid = 'message_attachments'::regclass
                  AND conname = 'message_attachments_kind_check'
            ) THEN
                ALTER TABLE message_attachments
                    ADD CONSTRAINT message_attachments_kind_check
                    CHECK (kind IN ('file', 'image', 'video', 'audio'));
            END IF;
        END
        $migration$;
        CREATE INDEX IF NOT EXISTS message_attachments_conversation_idx
            ON message_attachments (owner_user_id, conversation_id, created_at, id);
        CREATE INDEX IF NOT EXISTS message_attachments_staged_cleanup_idx
            ON message_attachments (created_at, id) WHERE message_id IS NULL;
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

        -- Receipts created before attachment-aware dreaming only certified the
        -- message body. Reprocess attached messages exactly once; receipts
        -- written by the current projection survive later application restarts.
        DELETE FROM memory_dream_receipts receipt
        WHERE receipt.projection_version < 2
          AND EXISTS (SELECT 1 FROM message_attachments attachment
                      WHERE attachment.message_id = receipt.source_message_id);
        UPDATE memory_dream_receipts
        SET projection_version=2
        WHERE projection_version < 2;
        ALTER TABLE memory_dream_receipts ALTER COLUMN projection_version SET DEFAULT 2;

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

        -- Questions are interaction state, not merely a projection of the newest run.
        -- Keeping one durable row per conversation prevents internal wake/event runs from
        -- silently superseding an unanswered ask_user call.
        CREATE UNIQUE INDEX IF NOT EXISTS tool_executions_question_scope_idx
            ON tool_executions (id, owner_user_id, conversation_id, run_id);
        CREATE TABLE IF NOT EXISTS pending_user_questions (
            conversation_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            run_id uuid NOT NULL,
            tool_execution_id uuid NOT NULL UNIQUE,
            created_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            reminder_due_at timestamp with time zone NOT NULL
                DEFAULT (clock_timestamp() + interval '900 seconds'),
            reminded_at timestamp with time zone,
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

        -- Version 3 tightens malformed attachment-prefix decoding. Existing frozen
        -- page membership prevents ordinary dreaming admission from revisiting old
        -- evidence, so invalidate that derived state once, through the same page
        -- deletion trigger used for source edits. No canonical content is deleted.
        DO $migration$
        BEGIN
            INSERT INTO harness_schema_migrations(name)
            VALUES ('2026-09-05-attachment-projection-v3')
            ON CONFLICT (name) DO NOTHING;
            IF FOUND THEN
                -- No-attachment projection returns the identical message content.
                -- Promote those unchanged indexes and whole-page/legacy receipts
                -- without spending provider calls to rediscover the same evidence.
                UPDATE agent_memories memory SET index_version=3
                WHERE memory.index_version=2 AND NOT EXISTS (
                    SELECT 1 FROM message_attachments attachment
                    WHERE attachment.message_id=memory.source_message_id);
                UPDATE memory_dream_receipts receipt SET projection_version=3
                WHERE receipt.projection_version=2
                  AND NOT EXISTS (SELECT 1 FROM message_attachments attachment
                      WHERE attachment.message_id=receipt.source_message_id)
                  AND (receipt.page_id IS NULL OR NOT EXISTS (
                      SELECT 1 FROM memory_dream_page_messages item
                      JOIN message_attachments attachment ON attachment.message_id=item.source_message_id
                      WHERE item.page_id=receipt.page_id));
                CREATE TEMP TABLE harness_projection_v3_sources ON COMMIT DROP AS
                SELECT DISTINCT source_message_id FROM (
                    SELECT item.source_message_id
                    FROM memory_dream_page_messages item
                    WHERE EXISTS (
                        SELECT 1 FROM memory_dream_receipts receipt
                        WHERE receipt.page_id=item.page_id AND receipt.projection_version < 3)
                       OR (NOT EXISTS (
                            SELECT 1 FROM memory_dream_receipts receipt
                            WHERE receipt.page_id=item.page_id AND receipt.projection_version >= 3)
                           AND EXISTS (
                            SELECT 1 FROM memory_dream_page_messages sibling
                            JOIN message_attachments attachment ON attachment.message_id=sibling.source_message_id
                            WHERE sibling.page_id=item.page_id))
                    UNION
                    SELECT source_message_id FROM memory_dream_receipts WHERE projection_version < 3
                    UNION
                    SELECT retirement.source_message_id FROM memory_index_retirements retirement
                    WHERE NOT EXISTS (
                        SELECT 1 FROM memory_dream_receipts receipt
                        WHERE receipt.source_message_id=retirement.source_message_id
                          AND receipt.stage=3 AND receipt.projection_version >= 3)
                ) stale;
                -- Also recover legacy retirements lacking page membership. The
                -- existing page trigger performs the same recovery for page siblings.
                INSERT INTO memory_index_jobs(source_message_id, memory_id)
                SELECT retirement.source_message_id, retirement.memory_id
                FROM memory_index_retirements retirement
                JOIN harness_projection_v3_sources stale USING(source_message_id)
                ON CONFLICT (source_message_id) DO UPDATE
                SET memory_id=COALESCE(memory_index_jobs.memory_id, EXCLUDED.memory_id),
                    available_at=clock_timestamp(), locked_at=NULL, lease_id=NULL,
                    last_error=NULL, updated_at=clock_timestamp();
                DELETE FROM memory_index_retirements retirement
                USING harness_projection_v3_sources stale
                WHERE retirement.source_message_id=stale.source_message_id;
                DELETE FROM memory_dream_pages page
                WHERE EXISTS (
                    SELECT 1 FROM memory_dream_page_messages item
                    JOIN harness_projection_v3_sources stale USING(source_message_id)
                    WHERE item.page_id=page.id);
                DELETE FROM memory_dream_receipts WHERE projection_version < 3;
            END IF;
        END
        $migration$;
        ALTER TABLE memory_dream_receipts ALTER COLUMN projection_version SET DEFAULT 3;

        -- Conservatively recover the latest unanswered historical question. Internal
        -- wake and cron turns do not count as human answers. The migration marker is
        -- essential: a dismissed question must never be resurrected on a later restart.
        WITH first_application AS (
            INSERT INTO harness_schema_migrations (name)
            VALUES ('2026-09-04-pending-user-question-backfill')
            ON CONFLICT (name) DO NOTHING
            RETURNING name
        )
        INSERT INTO pending_user_questions (
            conversation_id, owner_user_id, run_id, tool_execution_id,
            created_at, reminder_due_at, reminded_at)
        SELECT DISTINCT ON (candidate.conversation_id)
               candidate.conversation_id, candidate.owner_user_id, candidate.run_id,
               candidate.tool_execution_id, candidate.created_at,
               candidate.created_at + interval '900 seconds',
               CASE WHEN candidate.created_at + interval '900 seconds' <= clock_timestamp()
                    THEN candidate.created_at + interval '900 seconds' ELSE NULL END
        FROM (
            SELECT te.conversation_id, te.owner_user_id, te.run_id,
                   te.id AS tool_execution_id,
                   COALESCE(te.completed_at, te.requested_at) AS created_at,
                   r.created_at AS run_created_at
            FROM tool_executions te
            JOIN runs r ON r.id=te.run_id AND r.owner_user_id=te.owner_user_id
            CROSS JOIN first_application
            WHERE te.provider_tool_name='ask_user'
              AND te.status='succeeded' AND r.status='succeeded'
        ) candidate
        WHERE NOT EXISTS (
            SELECT 1 FROM runs later
            WHERE later.owner_user_id=candidate.owner_user_id
              AND later.conversation_id=candidate.conversation_id
              AND (later.created_at, later.id) > (candidate.run_created_at, candidate.run_id)
              AND NOT EXISTS (SELECT 1 FROM conversation_wakes wake
                              WHERE wake.delivered_run_id=later.id)
              AND NOT EXISTS (SELECT 1 FROM cron_job_runs cron
                              WHERE cron.run_id=later.id))
          AND NOT EXISTS (
              SELECT 1 FROM messages later_message
              WHERE later_message.owner_user_id=candidate.owner_user_id
                AND later_message.conversation_id=candidate.conversation_id
                AND later_message.role='user' AND later_message.run_id IS NULL
                AND later_message.created_at > candidate.created_at)
        ORDER BY candidate.conversation_id, candidate.created_at DESC,
                 candidate.tool_execution_id DESC
        ON CONFLICT (conversation_id) DO NOTHING;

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
        DO $$ BEGIN
            IF NOT EXISTS (
                SELECT 1 FROM pg_constraint
                WHERE conrelid='user_notification_events'::regclass
                  AND conname='user_notification_events_question_execution_fkey'
            ) THEN
                ALTER TABLE user_notification_events
                    ADD CONSTRAINT user_notification_events_question_execution_fkey
                    FOREIGN KEY (
                        question_execution_id, owner_user_id, conversation_id, run_id)
                    REFERENCES tool_executions (
                        id, owner_user_id, conversation_id, run_id)
                    ON DELETE CASCADE;
            END IF;
        END $$;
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
        -- in their own transaction. A database that predates claims has one row per endpoint.
        CREATE TABLE IF NOT EXISTS web_push_endpoint_claims (
            endpoint_sha256 bytea PRIMARY KEY CHECK (octet_length(endpoint_sha256)=32),
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            updated_at timestamp with time zone NOT NULL DEFAULT clock_timestamp()
        );
        DO $push_claims$
        BEGIN
            IF to_regclass('web_push_subscriptions_endpoint_idx') IS NOT NULL THEN
                INSERT INTO web_push_endpoint_claims (endpoint_sha256, owner_user_id)
                SELECT sha256(convert_to(endpoint, 'UTF8')), owner_user_id FROM web_push_subscriptions
                ON CONFLICT (endpoint_sha256) DO NOTHING;
                DROP INDEX web_push_subscriptions_endpoint_idx;
            END IF;
        END
        $push_claims$;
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

        -- Transcript cursors fed only the retired Dream idle tail. Dropped last, after
        -- every trigger function above was replaced without its projection note.
        DROP FUNCTION IF EXISTS harness_note_dream_projection_change(uuid);
        DROP TABLE IF EXISTS memory_dream_transcript_cursors;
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
    internal const int SchemaVersion = 1;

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

    // Serialized by one advisory lock, so a repeated job cannot interleave with another.
    private const long MigrationLockKey = 0x48524E534D494752; // "HRNSMIGR"

    internal static async Task MigrateAsync(IConfiguration configuration, CancellationToken cancellationToken = default)
    {
        var connectionString = ConfigurationValue.Required(
            configuration.GetConnectionString("PostgresMigration") ?? configuration.GetConnectionString("Postgres"),
            "ConnectionStrings:PostgresMigration");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var guard = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", connection, transaction))
        {
            guard.Parameters.AddWithValue("key", MigrationLockKey);
            await guard.ExecuteNonQueryAsync(cancellationToken);
        }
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
        command.Parameters.AddWithValue(
            "legacy_tool_output_preview_marker", LegacyToolOutputPreviewMarker);

        await command.ExecuteNonQueryAsync(cancellationToken);
        await AccountSchema.ApplyAsync(connection, transaction, cancellationToken);
        await using (var ownerRuntimes = new NpgsqlCommand(OwnerRuntimeSchema.Sql, connection, transaction))
            await ownerRuntimes.ExecuteNonQueryAsync(cancellationToken);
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
        await using (var goalWarnings = new NpgsqlCommand(GoalLedgerRunWarnings.SchemaSql, connection, transaction))
            await goalWarnings.ExecuteNonQueryAsync(cancellationToken);
        await using (var stepLimit = new NpgsqlCommand(RunStepLimit.SchemaSql, connection, transaction))
            await stepLimit.ExecuteNonQueryAsync(cancellationToken);
        await using (var steering = new NpgsqlCommand(RunSteeringStore.SchemaSql, connection, transaction))
            await steering.ExecuteNonQueryAsync(cancellationToken);
        await using (var goalRejections = new NpgsqlCommand(GoalLedgerStore.RejectedProposalConstraintSql, connection, transaction))
            await goalRejections.ExecuteNonQueryAsync(cancellationToken);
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
        await using (var goals = new NpgsqlCommand(PersistentGoalStore.SchemaSql, connection, transaction))
            await goals.ExecuteNonQueryAsync(cancellationToken);
        // The legacy goal migration reads messages through the rewind visibility predicate, so the
        // visibility columns must exist before it runs on a database upgraded from before rewinds.
        await using (var visibility = new NpgsqlCommand(TranscriptVisibility.SchemaSql, connection, transaction))
            await visibility.ExecuteNonQueryAsync(cancellationToken);
        await PersistentGoalStore.MigrateAsync(connection, transaction, cancellationToken);
        await DenyRuleStore.MigrateAsync(connection, transaction, cancellationToken);
        foreach (var schema in new[] { SkillStore.SchemaSql, SkillContextSession.SchemaSql, RuntimeStatusFrames.SchemaSql, NodeFrames.SchemaSql, ProjectInstructions.SchemaSql, SkillLearningStore.SchemaSql, GoalGuidanceStore.SchemaSql, MemoryWikiEnhancements.SchemaSql, CommandTemplateStore.SchemaSql, CodingSchema.SchemaSql, UpstreamStore.SchemaSql, CodingSchema.UpstreamForeignKeysSql, SideQuestionService.SchemaSql, LanguagePackStore.SchemaSql, McpSchema.SchemaSql, ChannelVoiceCoalescing.SchemaSql, ProjectDiagnosticsStore.SchemaSql, CompactedHistoryPayload.SchemaSql, ChannelVoiceActivityLog.SchemaSql, ChannelKnownNames.SchemaSql, CompanionSchema.SchemaSql })
        {
            await using var skillSchema = new NpgsqlCommand(schema, connection, transaction);
            await skillSchema.ExecuteNonQueryAsync(cancellationToken);
        }
        await ProviderRegistryStore.BootstrapAsync(connection, transaction, configuration, cancellationToken);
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
