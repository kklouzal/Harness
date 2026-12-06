/// <summary>
/// Schema 8: active memory (docs/design/active-memory.md, docs/memory.md#active-memory). Agent and binding settings, the
/// Wiki passage index and its jobs, the transcript full-text vector, the per-message note table, stored gate thresholds
/// with their history, calibration runs, and the instance reranking default. Applied after the schema-7 step, so a fresh
/// schema and a migrated one have the same column order.
/// </summary>
internal static class ActiveMemorySchema
{
    /// <summary>Longest recorded note, in UTF-16 code units (the design's 255 characters, kept well inside the column).</summary>
    internal const int MaximumNoteLength = 255;

    internal static readonly string Sql = $$"""
        -- Agent settings (section 2): off, summarize with the model, no past conversations.
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS active_memory boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS active_memory_summarize boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS active_memory_past_conversations boolean NOT NULL DEFAULT FALSE;

        -- Binding overrides: off unless chosen; summarize NULL means the agent's setting. A multi-user binding, or one
        -- whose memory_search tool is switched off, cannot have it on.
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS active_memory boolean NOT NULL DEFAULT FALSE;
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS active_memory_summarize text;
        DO $active_memory_bindings$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_bindings'::regclass
                AND conname='channel_bindings_active_memory_summarize_check') THEN
                ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_active_memory_summarize_check
                    CHECK (active_memory_summarize IN ('on', 'off'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_bindings'::regclass
                AND conname='channel_bindings_active_memory_check') THEN
                ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_active_memory_check
                    CHECK (NOT active_memory OR (NOT multi_user AND NOT ('{{MemoryTools.SearchName}}' = ANY (disabled_tools))));
            END IF;
        END $active_memory_bindings$;

        -- The Wiki passage index (section 3): each page's heading-delimited passages at its current revision, with a
        -- contextual header, an English full-text vector and an optional embedding of the current embedding profile.
        CREATE TABLE IF NOT EXISTS memory_wiki_passages (
            page_id uuid NOT NULL,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            page_revision bigint NOT NULL CHECK (page_revision > 0),
            ordinal integer NOT NULL CHECK (ordinal BETWEEN 0 AND {{WikiPassages.MaximumPassages - 1}}),
            header text NOT NULL CHECK (char_length(header) BETWEEN 1 AND {{WikiPassages.MaximumHeaderLength}}),
            content text NOT NULL CHECK (char_length(content) BETWEEN 1 AND {{WikiPassages.MaximumStoredContentLength}}),
            search_vector tsvector GENERATED ALWAYS AS (to_tsvector('english'::regconfig, header || E'\n' || content)) STORED,
            embedding public.vector,
            embedding_fingerprint bytea CHECK (octet_length(embedding_fingerprint) = 32),
            embedding_dimensions integer CHECK (embedding_dimensions BETWEEN 1 AND {{HarnessProviderLimits.MaxEmbeddingDimensions}}),
            PRIMARY KEY (page_id, ordinal),
            CONSTRAINT memory_wiki_passages_embedding_check CHECK ((embedding IS NULL) = (embedding_fingerprint IS NULL)
                AND (embedding IS NULL) = (embedding_dimensions IS NULL)
                AND (embedding IS NULL OR public.vector_dims(embedding) = embedding_dimensions)),
            FOREIGN KEY (page_id, owner_user_id, agent_id)
                REFERENCES agent_memory_wiki_pages (id, owner_user_id, agent_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS memory_wiki_passages_scope_idx
            ON memory_wiki_passages (owner_user_id, agent_id, embedding_fingerprint);
        CREATE INDEX IF NOT EXISTS memory_wiki_passages_search_idx ON memory_wiki_passages USING gin (search_vector);

        -- One job per page that changed since its passages were built (the memory indexer's queue for the Wiki).
        CREATE TABLE IF NOT EXISTS memory_wiki_passage_jobs (
            page_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            available_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            lease_id uuid,
            locked_at timestamptz,
            last_error text CHECK (char_length(last_error) <= 1000),
            FOREIGN KEY (page_id, owner_user_id, agent_id)
                REFERENCES agent_memory_wiki_pages (id, owner_user_id, agent_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS memory_wiki_passage_jobs_due_idx
            ON memory_wiki_passage_jobs (owner_user_id, available_at, page_id);
        CREATE OR REPLACE FUNCTION harness_enqueue_wiki_passages() RETURNS trigger LANGUAGE plpgsql AS $function$
        BEGIN
            INSERT INTO memory_wiki_passage_jobs (page_id, owner_user_id, agent_id)
            VALUES (NEW.id, NEW.owner_user_id, NEW.agent_id)
            -- A write during a build re-arms the job and revokes its lease: the running build's lease-fenced writes and its
            -- final delete then change nothing, so the newer revision is built next instead of being lost.
            ON CONFLICT (page_id) DO UPDATE
                SET available_at = clock_timestamp(), attempts = 0, last_error = NULL, lease_id = NULL, locked_at = NULL;
            RETURN NULL;
        END $function$;
        DROP TRIGGER IF EXISTS agent_memory_wiki_pages_enqueue_passages ON agent_memory_wiki_pages;
        CREATE TRIGGER agent_memory_wiki_pages_enqueue_passages
            AFTER INSERT OR UPDATE OF title, path, markdown ON agent_memory_wiki_pages
            FOR EACH ROW EXECUTE FUNCTION harness_enqueue_wiki_passages();
        -- Every page that has no current passage set yet (the first migration, or a restore of an older dump).
        INSERT INTO memory_wiki_passage_jobs (page_id, owner_user_id, agent_id)
        SELECT page.id, page.owner_user_id, page.agent_id FROM agent_memory_wiki_pages page
        WHERE NOT EXISTS (SELECT 1 FROM memory_wiki_passages passage
            WHERE passage.page_id = page.id AND passage.page_revision = page.revision)
        ON CONFLICT (page_id) DO NOTHING;

        -- Full-text vector of transcript recall (the hybrid search's lexical half), bounded like the summary sources.
        ALTER TABLE agent_memories ADD COLUMN IF NOT EXISTS search_vector tsvector
            GENERATED ALWAYS AS (to_tsvector('english'::regconfig, left(content, {{MemoryRecallSearch.MaximumIndexedTranscriptCharacters}}))) STORED;
        CREATE INDEX IF NOT EXISTS agent_memories_search_idx ON agent_memories USING gin (search_vector);

        -- One row per evaluated user input (section 9): the decision, its scores (never content) and, when a note was
        -- injected, the note. It renders before that message for as long as the message renders verbatim. input_offset is
        -- the UTF-16 offset in the message content where the note is inserted: 0 for the message, the start of a user
        -- steering append for a follow-up delivered at a tool boundary.
        CREATE TABLE IF NOT EXISTS active_memory_notes (
            anchor_message_id uuid NOT NULL REFERENCES messages (id) ON DELETE CASCADE,
            input_offset integer NOT NULL CHECK (input_offset >= 0),
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            conversation_id uuid NOT NULL,
            scope_id uuid NOT NULL REFERENCES execution_scopes (id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs (id) ON DELETE CASCADE,
            outcome text NOT NULL CHECK (outcome IN ({{ActiveMemoryOutcomes.Sql}})),
            mode text NOT NULL CHECK (mode IN ('summarize', 'strict')),
            content text CHECK (char_length(content) BETWEEN 1 AND 1024),
            source_keys text[] NOT NULL DEFAULT '{}' CHECK (cardinality(source_keys) <= 8),
            scores jsonb NOT NULL DEFAULT '{}'::jsonb CHECK (octet_length(scores::text) <= 4096),
            latency_ms integer NOT NULL CHECK (latency_ms >= 0),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (anchor_message_id, input_offset),
            CONSTRAINT active_memory_notes_injected_check CHECK ((content IS NOT NULL) = (outcome = 'injected')),
            FOREIGN KEY (agent_id, owner_user_id) REFERENCES agents (id, owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS active_memory_notes_scope_idx ON active_memory_notes (scope_id, created_at);
        CREATE INDEX IF NOT EXISTS active_memory_notes_agent_idx ON active_memory_notes (owner_user_id, agent_id, created_at);
        CREATE INDEX IF NOT EXISTS active_memory_notes_run_idx ON active_memory_notes (run_id);
        -- A message edited other than by an append no longer has the text its notes were chosen for.
        CREATE OR REPLACE FUNCTION harness_retire_edited_active_memory() RETURNS trigger LANGUAGE plpgsql AS $function$
        BEGIN
            DELETE FROM active_memory_notes WHERE anchor_message_id = NEW.id;
            RETURN NULL;
        END $function$;
        DROP TRIGGER IF EXISTS messages_retire_active_memory ON messages;
        CREATE TRIGGER messages_retire_active_memory AFTER UPDATE OF content ON messages
            FOR EACH ROW WHEN (NOT starts_with(NEW.content, OLD.content))
            EXECUTE FUNCTION harness_retire_edited_active_memory();

        -- Gate thresholds per agent and embedding/reranker profile (section 7): every version is kept (history, revert).
        -- The current one is the highest version of the profile; pinned is a manual override weekly calibration keeps.
        CREATE TABLE IF NOT EXISTS active_memory_thresholds (
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            profile_key text NOT NULL CHECK (char_length(profile_key) BETWEEN 1 AND 1100),
            version integer NOT NULL CHECK (version > 0),
            source text NOT NULL CHECK (source IN ('calibration', 'override', 'revert', 'reset')),
            pinned boolean NOT NULL DEFAULT FALSE,
            thresholds jsonb NOT NULL CHECK (octet_length(thresholds::text) <= 4096),
            calibration_id uuid,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (owner_user_id, agent_id, profile_key, version),
            FOREIGN KEY (agent_id, owner_user_id) REFERENCES agents (id, owner_user_id) ON DELETE CASCADE
        );

        -- Weekly calibration runs (section 10): scores, labels and fitted values only, never message or memory text.
        CREATE TABLE IF NOT EXISTS active_memory_calibrations (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            agent_id uuid NOT NULL,
            profile_key text NOT NULL CHECK (char_length(profile_key) BETWEEN 1 AND 1100),
            status text NOT NULL CHECK (status IN ('running', 'applied', 'unchanged', 'insufficient', 'failed')),
            lease_until timestamptz,
            started_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            completed_at timestamptz,
            report jsonb NOT NULL DEFAULT '{}'::jsonb CHECK (octet_length(report::text) <= 65536),
            error text CHECK (char_length(error) <= 1000),
            FOREIGN KEY (agent_id, owner_user_id) REFERENCES agents (id, owner_user_id) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS active_memory_calibrations_agent_idx
            ON active_memory_calibrations (owner_user_id, agent_id, started_at DESC);
        CREATE UNIQUE INDEX IF NOT EXISTS active_memory_calibrations_running_idx
            ON active_memory_calibrations (owner_user_id, agent_id) WHERE status = 'running';

        -- The instance default reranker (section 6), a shared service like every auxiliary default.
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_reranking_provider_id uuid;
        DO $reranking_default$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='provider_defaults'::regclass
                AND conname='provider_defaults_reranking_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_reranking_fkey
                    FOREIGN KEY (default_reranking_provider_id) REFERENCES providers (id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='provider_defaults'::regclass
                AND conname='provider_defaults_private_no_reranking') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_private_no_reranking CHECK (
                    owner_user_id IS NULL OR default_reranking_provider_id IS NULL);
            END IF;
        END $reranking_default$;
        """;

    /// <summary>Owners whose Wiki has passage work, for the memory indexer's rotation (SystemProjections lists definers).</summary>
    internal const string OwnersWithPassageJobsSql = """
        CREATE OR REPLACE FUNCTION harness_owners_with_wiki_passage_jobs() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active'
              AND EXISTS (SELECT 1 FROM memory_wiki_passage_jobs job WHERE job.owner_user_id=account.id)
            ORDER BY account.id
            $fn$;
        CREATE OR REPLACE FUNCTION harness_owners_with_active_memory() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active'
              AND (EXISTS (SELECT 1 FROM agents agent WHERE agent.owner_user_id=account.id AND agent.active_memory)
                OR EXISTS (SELECT 1 FROM channel_bindings binding WHERE binding.owner_user_id=account.id AND binding.active_memory))
            ORDER BY account.id
            $fn$;
        """;
}

/// <summary>
/// Schema 19: "Calibrate now" (docs/memory.md#weekly-calibration). The owner's request for a calibration of one agent
/// outside the weekly schedule is one nullable timestamp on the agent; the calibration worker clears it when the run
/// starts (or cannot start for want of a provider). The owner scan also returns owners with a pending request, so an
/// agent can be calibrated before active memory is turned on.
/// </summary>
internal static class ActiveMemoryCalibrationRequestSchema
{
    internal const string Sql = """
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS active_memory_calibration_requested_at timestamptz;
        CREATE OR REPLACE FUNCTION harness_owners_with_active_memory() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active'
              AND (EXISTS (SELECT 1 FROM agents agent WHERE agent.owner_user_id=account.id
                    AND (agent.active_memory OR agent.active_memory_calibration_requested_at IS NOT NULL))
                OR EXISTS (SELECT 1 FROM channel_bindings binding WHERE binding.owner_user_id=account.id AND binding.active_memory))
            ORDER BY account.id
            $fn$;
        """;

    // Schema 53: the same owner projection includes enabled private voice bindings.
    internal const string VoiceDevicesSql = """
        CREATE OR REPLACE FUNCTION harness_owners_with_active_memory() RETURNS SETOF uuid
            LANGUAGE sql STABLE SECURITY DEFINER AS
            $fn$
            SELECT account.id FROM users account
            WHERE account.state='active'
              AND (EXISTS (SELECT 1 FROM agents agent WHERE agent.owner_user_id=account.id
                    AND (agent.active_memory OR agent.active_memory_calibration_requested_at IS NOT NULL))
                OR EXISTS (SELECT 1 FROM channel_bindings binding WHERE binding.owner_user_id=account.id AND binding.active_memory)
                OR EXISTS (SELECT 1 FROM esphome_voice_devices voice WHERE voice.owner_user_id=account.id AND voice.enabled AND voice.active_memory))
            ORDER BY account.id
            $fn$;
        """;
}

/// <summary>What one evaluation of a user input decided (active_memory_notes.outcome).</summary>
internal static class ActiveMemoryOutcomes
{
    internal const string Injected = "injected";
    internal const string Trivial = "trivial";
    internal const string NoCandidates = "no_candidates";
    internal const string Gated = "gated";
    internal const string Repeated = "repeated";
    internal const string ModelNone = "model_none";
    internal const string Rejected = "rejected";
    internal const string Unavailable = "unavailable";
    internal const string Uncalibrated = "uncalibrated";

    internal static readonly string[] All = [Injected, Trivial, NoCandidates, Gated, Repeated, ModelNone, Rejected, Unavailable, Uncalibrated];

    internal static readonly string Sql = string.Join(", ", All.Select(value => $"'{value}'"));
}
