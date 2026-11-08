using Npgsql;

/// <summary>
/// The fixed provider scope (spec 9.2.1): the canonical kind decides, and no client chooses it. <c>codex</c> and
/// <c>claude-code</c> are private to one owner; every other kind is a shared instance service with no owner.
/// </summary>
internal static class ProviderScope
{
    internal const string Instance = "instance";
    internal const string Personal = "personal";

    internal static bool IsNative(string type) => type is ProviderTypes.Codex or ProviderTypes.ClaudeCode;

    internal static string Of(string type) => IsNative(type) ? Personal : Instance;
}

internal static class ProviderDefaultRoles
{
    // Column and the role name recorded when a default is explicitly unavailable.
    internal static readonly (string Column, string Role)[] Auxiliary =
    [
        ("default_goal_ledger_provider_id", "goal_ledger"),
        ("default_skill_learning_provider_id", "skill_learning"),
        ("default_compaction_provider_id", "compaction"),
        ("default_memory_curator_provider_id", "memory_curator"),
        ("default_embedding_provider_id", "embedding"),
        ("default_speech_to_text_provider_id", "speech_to_text"),
        ("default_text_to_speech_provider_id", "text_to_speech"),
        ("default_image_generation_provider_id", "image_generation"),
        ("default_music_generation_provider_id", "music_generation"),
        ("default_sound_effect_generation_provider_id", "sound_effect_generation"),
    ];

    internal const string InstanceChatRole = "chat";
}

/// <summary>
/// The fixed provider scope (spec 8.2): instance rows and each owner's native rows, simple foreign keys plus the union
/// checks, the instance defaults row, and the retirement and maintenance queues. Every migration reapplies it.
/// </summary>
internal static class ProviderScopeMigration
{
    internal const string StructureSql = """
        -- Attribution only: the account that configured a shared service, never its owner (spec 9.4).
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS created_by_user_id uuid;
        -- Set when a removal is fenced: no new reference or dispatch, and the row goes once no owner depends on it.
        ALTER TABLE providers ADD COLUMN IF NOT EXISTS retiring_at timestamptz;
        -- A role whose default was invalid at conversion stays unavailable, with no fallback, until an Administrator chooses one.
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS unavailable_default_roles text[] NOT NULL DEFAULT '{}';
        CREATE TABLE IF NOT EXISTS provider_maintenance_requests (
            id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
            -- NULL: the instance defaults or the goal/compaction runtime settings changed (every held ledger is
            -- retried). Otherwise the shared provider whose configuration changed.
            provider_id uuid,
            owner_cursor uuid,
            requested_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT provider_maintenance_requests_target_key UNIQUE NULLS NOT DISTINCT (provider_id)
        );
        CREATE TABLE IF NOT EXISTS provider_retirements (
            provider_id uuid PRIMARY KEY REFERENCES providers (id) ON DELETE CASCADE,
            replacement_provider_id uuid,
            replacement_model text,
            requested_by_user_id uuid,
            requested_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            owner_cursor uuid,
            -- Owners a complete pass found still holding active work; a safe aggregate for the administrative status.
            owners_pending integer NOT NULL DEFAULT 0 CHECK (owners_pending >= 0),
            pass_owners_pending integer NOT NULL DEFAULT 0 CHECK (pass_owners_pending >= 0),
            blocker text CHECK (char_length(blocker) <= 500)
        );
        """;

    // Simple keys: the union of "shared or own" cannot be a foreign key (spec 8.2), so the triggers below check it.
    private const string SimpleKeysSql = """
        DO $scope$
        DECLARE item record;
        BEGIN
            FOR item IN SELECT * FROM (VALUES
                ('conversations', 'conversations_provider_fkey', 'provider_id', ''),
                ('projects', 'projects_default_provider_fkey', 'default_provider_id', 'ON DELETE SET NULL'),
                ('provider_defaults', 'provider_defaults_chat_fkey', 'default_chat_provider_id', ''),
                ('provider_defaults', 'provider_defaults_goal_ledger_fkey', 'default_goal_ledger_provider_id', ''),
                ('provider_defaults', 'provider_defaults_skill_learning_fkey', 'default_skill_learning_provider_id', ''),
                ('provider_defaults', 'provider_defaults_compaction_fkey', 'default_compaction_provider_id', ''),
                ('provider_defaults', 'provider_defaults_memory_curator_fkey', 'default_memory_curator_provider_id', ''),
                ('provider_defaults', 'provider_defaults_embedding_fkey', 'default_embedding_provider_id', ''),
                ('provider_defaults', 'provider_defaults_speech_to_text_fkey', 'default_speech_to_text_provider_id', ''),
                ('provider_defaults', 'provider_defaults_text_to_speech_fkey', 'default_text_to_speech_provider_id', ''),
                ('provider_defaults', 'provider_defaults_image_generation_fkey', 'default_image_generation_provider_id', '')
                ) AS key(relation, name, target, action)
            LOOP
                IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid=item.relation::regclass AND conname=item.name) THEN
                    EXECUTE format('ALTER TABLE %I ADD CONSTRAINT %I FOREIGN KEY (%I) REFERENCES providers (id) %s',
                        item.relation, item.name, item.target, item.action);
                END IF;
            END LOOP;
        END $scope$;
        """;

    // Rerun on every migration: the definitions are the schema, and a foreign row must fail the same way an absent one does.
    internal const string RulesSql = """
        DO $scope$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='providers'::regclass AND conname='providers_scope_by_kind') THEN
                ALTER TABLE providers ADD CONSTRAINT providers_scope_by_kind
                    CHECK ((type IN ('codex', 'claude-code')) = (owner_user_id IS NOT NULL));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='provider_defaults'::regclass AND conname='provider_defaults_private_chat_only') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_private_chat_only CHECK (
                    owner_user_id IS NULL OR (
                        default_chat_provider_id IS NOT NULL AND unavailable_default_roles = '{}'
                        AND default_goal_ledger_provider_id IS NULL AND default_skill_learning_provider_id IS NULL
                        AND default_compaction_provider_id IS NULL AND default_memory_curator_provider_id IS NULL
                        AND default_embedding_provider_id IS NULL AND default_speech_to_text_provider_id IS NULL
                        AND default_text_to_speech_provider_id IS NULL AND default_image_generation_provider_id IS NULL));
            END IF;
        END $scope$;
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS effective_compaction_provider_id uuid
            GENERATED ALWAYS AS (CASE WHEN 'compaction' = ANY(unavailable_default_roles) THEN NULL
                ELSE COALESCE(default_compaction_provider_id, default_chat_provider_id) END) STORED;
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS effective_memory_curator_provider_id uuid
            GENERATED ALWAYS AS (CASE WHEN 'memory_curator' = ANY(unavailable_default_roles) THEN NULL
                WHEN default_memory_curator_provider_id IS NOT NULL THEN default_memory_curator_provider_id
                WHEN 'compaction' = ANY(unavailable_default_roles) THEN NULL
                ELSE COALESCE(default_compaction_provider_id, default_chat_provider_id) END) STORED;
        INSERT INTO provider_defaults (owner_user_id) VALUES (NULL) ON CONFLICT (owner_user_id) DO NOTHING;

        -- A personal preference that names a provider being removed no longer counts while maintenance clears it.
        CREATE OR REPLACE FUNCTION harness_effective_chat_provider(owner uuid) RETURNS uuid
            LANGUAGE sql STABLE AS $function$
            SELECT COALESCE(
                (SELECT d.default_chat_provider_id FROM provider_defaults d
                    JOIN providers p ON p.id=d.default_chat_provider_id AND p.retiring_at IS NULL
                    WHERE d.owner_user_id=owner),
                (SELECT d.default_chat_provider_id FROM provider_defaults d WHERE d.owner_user_id IS NULL))
            $function$;

        CREATE OR REPLACE FUNCTION harness_reject_provider_reference(constraint_name text) RETURNS void
            LANGUAGE plpgsql AS $function$
        BEGIN
            RAISE EXCEPTION 'The selected provider is unavailable.'
                USING ERRCODE='foreign_key_violation', CONSTRAINT=constraint_name;
        END $function$;

        -- Fires before the foreign key, so a foreign private provider reads exactly as an absent one. Within an
        -- owner's transaction row-level security hides it anyway; the predicate also binds the schema owner.
        CREATE OR REPLACE FUNCTION harness_validate_conversation_provider() RETURNS trigger
            LANGUAGE plpgsql AS $function$
        BEGIN
            IF NEW.provider_id IS NOT NULL AND (TG_OP='INSERT' OR NEW.provider_id IS DISTINCT FROM OLD.provider_id
                    OR NEW.owner_user_id IS DISTINCT FROM OLD.owner_user_id)
                AND NOT EXISTS (
                    SELECT 1 FROM providers p WHERE p.id=NEW.provider_id AND p.retiring_at IS NULL
                        AND (p.owner_user_id IS NULL OR p.owner_user_id=NEW.owner_user_id)) THEN
                PERFORM harness_reject_provider_reference('conversations_provider_fkey');
            END IF;
            RETURN NEW;
        END $function$;
        DROP TRIGGER IF EXISTS conversations_validate_provider ON conversations;
        CREATE TRIGGER conversations_validate_provider BEFORE INSERT OR UPDATE OF provider_id, owner_user_id ON conversations
            FOR EACH ROW EXECUTE FUNCTION harness_validate_conversation_provider();

        CREATE OR REPLACE FUNCTION harness_validate_project_provider() RETURNS trigger
            LANGUAGE plpgsql AS $function$
        BEGIN
            IF NEW.default_provider_id IS NOT NULL AND (TG_OP='INSERT' OR NEW.default_provider_id IS DISTINCT FROM OLD.default_provider_id
                    OR NEW.owner_user_id IS DISTINCT FROM OLD.owner_user_id)
                AND NOT EXISTS (
                    SELECT 1 FROM providers p WHERE p.id=NEW.default_provider_id AND p.retiring_at IS NULL
                        AND (p.owner_user_id IS NULL OR p.owner_user_id=NEW.owner_user_id)) THEN
                PERFORM harness_reject_provider_reference('projects_default_provider_fkey');
            END IF;
            RETURN NEW;
        END $function$;
        DROP TRIGGER IF EXISTS projects_validate_provider ON projects;
        CREATE TRIGGER projects_validate_provider BEFORE INSERT OR UPDATE OF default_provider_id, owner_user_id ON projects
            FOR EACH ROW EXECUTE FUNCTION harness_validate_project_provider();

        -- Instance defaults name shared services only; a private row may name the shared union or the owner's native provider.
        CREATE OR REPLACE FUNCTION harness_validate_provider_defaults() RETURNS trigger
            LANGUAGE plpgsql AS $function$
        DECLARE
            selected uuid;
        BEGIN
            FOREACH selected IN ARRAY ARRAY[NEW.default_chat_provider_id, NEW.default_goal_ledger_provider_id,
                NEW.default_skill_learning_provider_id, NEW.default_compaction_provider_id, NEW.default_memory_curator_provider_id,
                NEW.default_embedding_provider_id, NEW.default_speech_to_text_provider_id, NEW.default_text_to_speech_provider_id,
                NEW.default_image_generation_provider_id, NEW.default_music_generation_provider_id,
                NEW.default_sound_effect_generation_provider_id]
            LOOP
                IF selected IS NOT NULL AND NOT EXISTS (
                    SELECT 1 FROM providers p WHERE p.id=selected AND p.retiring_at IS NULL
                        AND (p.owner_user_id IS NULL OR (NEW.owner_user_id IS NOT NULL AND p.owner_user_id=NEW.owner_user_id))) THEN
                    PERFORM harness_reject_provider_reference('provider_defaults_scope_reference');
                END IF;
            END LOOP;
            RETURN NEW;
        END $function$;
        DROP TRIGGER IF EXISTS provider_defaults_validate ON provider_defaults;
        CREATE TRIGGER provider_defaults_validate BEFORE INSERT OR UPDATE ON provider_defaults
            FOR EACH ROW EXECUTE FUNCTION harness_validate_provider_defaults();

        -- Scope never changes after creation: a provider cannot move between an owner and the instance, or between owners.
        CREATE OR REPLACE FUNCTION harness_reject_provider_scope_change() RETURNS trigger
            LANGUAGE plpgsql AS $function$
        BEGIN
            RAISE EXCEPTION 'A provider''s scope cannot change.' USING ERRCODE='check_violation', CONSTRAINT='providers_scope_by_kind';
        END $function$;
        DROP TRIGGER IF EXISTS providers_scope_immutable ON providers;
        CREATE TRIGGER providers_scope_immutable BEFORE UPDATE OF owner_user_id ON providers
            FOR EACH ROW WHEN (OLD.owner_user_id IS DISTINCT FROM NEW.owner_user_id)
            EXECUTE FUNCTION harness_reject_provider_scope_change();

        -- One owner's share of a global change. The per-owner trigger paths cannot reach it: a shared row has no owner
        -- and row-level security shows a transaction one owner's ledgers (spec 8.3).
        CREATE OR REPLACE FUNCTION harness_retry_goal_configuration_for_owner(owner uuid, provider uuid) RETURNS integer
            LANGUAGE sql AS $function$
            WITH retried AS (
                UPDATE goal_ledgers ledger SET dirty_generation=dirty_generation+1
                FROM execution_scopes scope WHERE ledger.scope_id=scope.id
                    AND scope.owner_user_id=owner
                    AND (ledger.dirty_generation>ledger.observed_generation
                        OR ledger.failed_generation>=ledger.observed_generation)
                    AND (provider IS NULL
                        OR EXISTS (SELECT 1 FROM provider_defaults defaults
                            WHERE defaults.owner_user_id IS NULL
                              AND (defaults.default_goal_ledger_provider_id=provider
                                OR defaults.effective_compaction_provider_id=provider))
                        OR EXISTS (SELECT 1 FROM conversations conversation
                            WHERE conversation.id=scope.conversation_id
                              AND conversation.owner_user_id=owner
                              AND conversation.provider_id=provider))
                RETURNING 1)
            SELECT count(*)::integer FROM retried
            $function$;
        CREATE OR REPLACE FUNCTION harness_request_provider_maintenance(provider uuid) RETURNS void
            LANGUAGE sql AS $function$
            INSERT INTO provider_maintenance_requests (provider_id) VALUES (provider)
            ON CONFLICT (provider_id) DO UPDATE SET owner_cursor=NULL, requested_at=clock_timestamp()
            $function$;
        """;

    internal static async Task ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await ExecuteAsync(StructureSql, connection, transaction, cancellationToken);
        await ExecuteAsync(SimpleKeysSql, connection, transaction, cancellationToken);
        await ExecuteAsync("INSERT INTO provider_registry_imports (singleton) VALUES (TRUE) ON CONFLICT (singleton) DO NOTHING;",
            connection, transaction, cancellationToken);
        await ExecuteAsync(RulesSql, connection, transaction, cancellationToken);
    }

    private static async Task ExecuteAsync(string sql, NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
