/// <summary>
/// Schema 10: user feedback and its curation (docs/design/feedback.md). One row per submission and its PNG screenshots,
/// stored in the database beside it: a screenshot belongs to no agent, conversation or workspace, so the managed
/// attachment store (message_attachments, which requires all three) does not fit. Curation adds the review thread
/// (triage, Administrator messages, curator replies and the Mark ready / Decline / Reopen events), the durable curation
/// jobs, the overview topics with their versions and membership, and the submissions' embeddings. Row-level security
/// lets a submitter create and read their own feedback; an active Administrator reads all of it, and only an active
/// Administrator reads or writes any curation row (<see cref="RowLevelSecurity.FeedbackTables"/>). Deleting an account
/// deletes its feedback through the cascade. Applied after the schema-9 step, so a fresh schema and a migrated one have
/// the same column order.
/// </summary>
internal static class FeedbackSchema
{
    internal static readonly string Sql = $$"""
        CREATE TABLE IF NOT EXISTS feedback (
            id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            category text NOT NULL CONSTRAINT feedback_category_check
                CHECK (category IN ({{FeedbackContract.SqlList(FeedbackContract.Categories)}})),
            body text NOT NULL CONSTRAINT feedback_body_check
                CHECK (body = btrim(body) AND char_length(body) BETWEEN 1 AND {{FeedbackContract.MaximumBodyLength}}),
            -- The submitter's optional diagnostic context, validated and rebuilt by the server (FeedbackContext).
            context jsonb CONSTRAINT feedback_context_check
                CHECK (jsonb_typeof(context) = 'object' AND octet_length(context::text) <= {{FeedbackContract.MaximumStoredContextBytes}}),
            -- The Administrators' workflow. Only an Administrator's action changes it (never curation).
            review_state text NOT NULL DEFAULT 'awaiting_review' CONSTRAINT feedback_review_state_check
                CHECK (review_state IN ({{FeedbackContract.SqlList(FeedbackContract.ReviewStates)}})),
            -- The overview topic's decision, copied onto each ready member when an Administrator sets it.
            resolution text CONSTRAINT feedback_resolution_check
                CHECK (resolution IN ({{FeedbackContract.SqlList(FeedbackContract.Resolutions)}})),
            admin_note text CONSTRAINT feedback_admin_note_check
                CHECK (char_length(admin_note) BETWEEN 1 AND {{FeedbackContract.MaximumAdminNoteLength}}),
            -- Mark ready: the Administrator's direction, verbatim, and which review message's analysis it froze.
            admin_direction text CONSTRAINT feedback_admin_direction_check
                CHECK (char_length(admin_direction) BETWEEN 1 AND {{FeedbackContract.MaximumDirectionLength}}),
            ready_sequence integer CHECK (ready_sequence >= 1),
            decline_reason text CONSTRAINT feedback_decline_reason_check
                CHECK (char_length(decline_reason) BETWEEN 1 AND {{FeedbackContract.MaximumDeclineReasonLength}}),
            state_changed_by uuid REFERENCES users (id) ON DELETE SET NULL,
            state_changed_at timestamptz,
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CONSTRAINT feedback_ready_check CHECK ((review_state = 'ready') = (admin_direction IS NOT NULL)),
            CONSTRAINT feedback_resolution_ready_check CHECK (resolution IS NULL OR review_state = 'ready'),
            CONSTRAINT feedback_decline_check CHECK (decline_reason IS NULL OR review_state = 'declined')
        );
        CREATE INDEX IF NOT EXISTS feedback_owner_created_idx ON feedback (owner_user_id, created_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS feedback_created_idx ON feedback (created_at DESC, id DESC);
        CREATE INDEX IF NOT EXISTS feedback_review_state_idx ON feedback (review_state, created_at DESC, id DESC);

        -- At most MaximumScreenshots of at most MaximumScreenshotBytes each, so a submission's total is bounded here too.
        CREATE TABLE IF NOT EXISTS feedback_screenshots (
            id uuid PRIMARY KEY,
            feedback_id uuid NOT NULL REFERENCES feedback (id) ON DELETE CASCADE,
            ordinal integer NOT NULL CHECK (ordinal BETWEEN 0 AND {{FeedbackContract.MaximumScreenshots - 1}}),
            width integer NOT NULL CHECK (width BETWEEN 1 AND {{FeedbackContract.MaximumScreenshotSide}}),
            height integer NOT NULL CHECK (height BETWEEN 1 AND {{FeedbackContract.MaximumScreenshotSide}}),
            byte_length integer NOT NULL CHECK (byte_length BETWEEN 1 AND {{FeedbackContract.MaximumScreenshotBytes}}),
            content bytea NOT NULL CHECK (octet_length(content) = byte_length),
            UNIQUE (feedback_id, ordinal)
        );
        -- PNG is already compressed: store it out of line without another compression attempt.
        -- Only when it differs, so a repeated migration takes no lock.
        DO $feedback_storage$ BEGIN
            IF (SELECT attstorage FROM pg_attribute WHERE attrelid = 'feedback_screenshots'::regclass AND attname = 'content') <> 'e' THEN
                ALTER TABLE feedback_screenshots ALTER COLUMN content SET STORAGE EXTERNAL;
            END IF;
        END $feedback_storage$;

        -- The review thread, append-only (every curation output is a new row): the triage, each Administrator message,
        -- each curator reply, and the Mark ready / Decline / Reopen events. A curator row carries its validated analysis.
        CREATE TABLE IF NOT EXISTS feedback_review_messages (
            id uuid PRIMARY KEY,
            feedback_id uuid NOT NULL REFERENCES feedback (id) ON DELETE CASCADE,
            sequence integer NOT NULL CHECK (sequence BETWEEN 1 AND {{FeedbackContract.MaximumThreadMessages}}),
            kind text NOT NULL CHECK (kind IN ({{FeedbackContract.SqlList(FeedbackContract.MessageKinds)}})),
            author_user_id uuid REFERENCES users (id) ON DELETE SET NULL,
            body text CHECK (char_length(body) BETWEEN 1 AND {{FeedbackCurationOutput.MaximumReplyLength}}),
            analysis jsonb CHECK (jsonb_typeof(analysis) = 'object' AND octet_length(analysis::text) <= {{FeedbackCurationOutput.MaximumStoredBytes}}),
            -- The curator call that wrote it: provider and model as they were, and its accounting.
            provider_name text CHECK (char_length(provider_name) <= 200),
            provider_model text CHECK (char_length(provider_model) <= 200),
            steps integer CHECK (steps >= 0),
            prompt_tokens bigint CHECK (prompt_tokens >= 0),
            completion_tokens bigint CHECK (completion_tokens >= 0),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            UNIQUE (feedback_id, sequence),
            CHECK ((kind IN ('triage', 'curator')) = (analysis IS NOT NULL)),
            CHECK (kind IN ('declined', 'reopened') OR body IS NOT NULL)
        );

        -- Overview topics: what several ready submissions say together. Content lives in versions; status is the
        -- Administrators' decision, copied onto every ready member.
        CREATE TABLE IF NOT EXISTS feedback_topics (
            id uuid PRIMARY KEY,
            status text NOT NULL DEFAULT 'open' CHECK (status IN ({{FeedbackContract.SqlList(FeedbackContract.TopicStatuses)}})),
            current_version integer NOT NULL DEFAULT 1 CHECK (current_version >= 1),
            -- Merged into another topic, or left without members: kept with its history, out of the overview.
            retired_at timestamptz,
            merged_into uuid REFERENCES feedback_topics (id) ON DELETE SET NULL,
            status_changed_by uuid REFERENCES users (id) ON DELETE SET NULL,
            status_changed_at timestamptz,
            revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CHECK (merged_into IS NULL OR (retired_at IS NOT NULL AND merged_into <> id))
        );
        CREATE TABLE IF NOT EXISTS feedback_topic_versions (
            topic_id uuid NOT NULL REFERENCES feedback_topics (id) ON DELETE CASCADE,
            version integer NOT NULL CHECK (version >= 1),
            content jsonb NOT NULL CHECK (jsonb_typeof(content) = 'object' AND octet_length(content::text) <= {{FeedbackCurationOutput.MaximumStoredBytes}}),
            -- The members it was written from: a topic whose members differ is stale until it is rewritten.
            member_ids uuid[] NOT NULL,
            origin text NOT NULL CHECK (origin IN ('created', 'joined', 'refreshed', 'merged', 'split')),
            -- The submission whose Mark ready wrote it (no foreign key: history outlives a deleted submission).
            feedback_id uuid,
            created_by uuid REFERENCES users (id) ON DELETE SET NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY (topic_id, version)
        );
        CREATE TABLE IF NOT EXISTS feedback_topic_members (
            feedback_id uuid PRIMARY KEY REFERENCES feedback (id) ON DELETE CASCADE,
            topic_id uuid NOT NULL REFERENCES feedback_topics (id) ON DELETE CASCADE,
            -- What this submission added to its topic, as the curator attributed it.
            contribution text CHECK (char_length(contribution) BETWEEN 1 AND {{FeedbackCurationOutput.MaximumContributionLength}}),
            joined_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );
        CREATE INDEX IF NOT EXISTS feedback_topic_members_topic_idx ON feedback_topic_members (topic_id);

        -- Durable curation work. A job is deleted when its result is written; a failed one stays, with its error, until an
        -- Administrator retries it. Outages defer a job without counting an attempt.
        CREATE TABLE IF NOT EXISTS feedback_curation_jobs (
            id uuid PRIMARY KEY,
            kind text NOT NULL CHECK (kind IN ({{FeedbackContract.SqlList(FeedbackContract.JobKinds)}})),
            feedback_id uuid REFERENCES feedback (id) ON DELETE CASCADE,
            topic_id uuid REFERENCES feedback_topics (id) ON DELETE CASCADE,
            state text NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'running', 'failed')),
            attempts integer NOT NULL DEFAULT 0 CHECK (attempts >= 0),
            available_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            lease_id uuid,
            lease_until timestamptz,
            last_error text CHECK (char_length(last_error) BETWEEN 1 AND 1000),
            requested_by uuid REFERENCES users (id) ON DELETE SET NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            CHECK ((kind IN ('triage', 'reply', 'overview')) = (feedback_id IS NOT NULL)),
            CHECK (kind = 'refresh' OR topic_id IS NULL),
            CHECK ((state = 'running') = (lease_id IS NOT NULL AND lease_until IS NOT NULL))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS feedback_curation_jobs_feedback_idx ON feedback_curation_jobs (feedback_id, kind)
            WHERE feedback_id IS NOT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS feedback_curation_jobs_refresh_idx
            ON feedback_curation_jobs (COALESCE(topic_id, '00000000-0000-0000-0000-000000000000'::uuid)) WHERE kind = 'refresh';
        CREATE INDEX IF NOT EXISTS feedback_curation_jobs_due_idx ON feedback_curation_jobs (available_at) WHERE state = 'pending';

        -- One vector per submission in the current embedding space (EmbeddingIndexProfile.Fingerprint); a vector of another
        -- space is never compared and is replaced when the submission is next embedded.
        CREATE TABLE IF NOT EXISTS feedback_embeddings (
            feedback_id uuid PRIMARY KEY REFERENCES feedback (id) ON DELETE CASCADE,
            fingerprint bytea NOT NULL CHECK (octet_length(fingerprint) = 32),
            dimensions integer NOT NULL CHECK (dimensions BETWEEN 1 AND {{HarnessProviderLimits.MaxEmbeddingDimensions}}),
            embedding public.vector NOT NULL CHECK (public.vector_dims(embedding) = dimensions),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp()
        );

        -- Account deletion is the only way a submission is deleted (no role has a delete policy on feedback; the account row
        -- cascades). Feedback goes with the account, so text derived from it goes too: every topic version written from it
        -- (or citing it, such as a split's copy) loses its title, description and the findings citing it, and a topic left
        -- without members is retired as Decline retires one. This is the one change to written history. SECURITY DEFINER:
        -- the deleting account's own transaction cannot read the curation tables (Administrators only). BEFORE DELETE, so the
        -- membership is still there; an earlier row of the same cascading statement is already invisible, so a topic whose
        -- members all go with one account is retired too.
        CREATE OR REPLACE FUNCTION harness_redact_deleted_feedback()
        RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS $redact$
        DECLARE
            cited jsonb := jsonb_build_array(jsonb_build_object('feedbackIds', jsonb_build_array(OLD.id::text)));
        BEGIN
            UPDATE feedback_topic_versions v SET content = v.content
                || jsonb_build_object(
                    'title', 'Redacted: a submission it was written from was deleted with its account',
                    'description', 'This version''s title and description were removed with a deleted account''s feedback. '
                        || 'Findings attributed only to other submissions are kept.',
                    'findings', COALESCE((SELECT jsonb_agg(kept.finding ORDER BY kept.position)
                        FROM jsonb_array_elements(v.content->'findings') WITH ORDINALITY AS kept(finding, position)
                        WHERE NOT (kept.finding->'feedbackIds') ? OLD.id::text), '[]'::jsonb))
            WHERE OLD.id = ANY(v.member_ids) OR v.content->'findings' @> cited;
            UPDATE feedback_topics t SET retired_at = clock_timestamp(), revision = t.revision + 1, updated_at = clock_timestamp()
            FROM feedback_topic_members m
            WHERE m.feedback_id = OLD.id AND t.id = m.topic_id AND t.retired_at IS NULL
                AND NOT EXISTS (SELECT 1 FROM feedback_topic_members other JOIN feedback f ON f.id = other.feedback_id
                    WHERE other.topic_id = t.id AND other.feedback_id <> OLD.id);
            RETURN OLD;
        END $redact$;
        -- Pinned to the migrating schema and not callable by anyone: only the trigger runs it.
        DO $feedback_definers$
        DECLARE definer regprocedure;
        BEGIN
            FOR definer IN SELECT p.oid::regprocedure FROM pg_proc p
                WHERE p.pronamespace = current_schema()::regnamespace AND p.prosecdef AND p.proname = 'harness_redact_deleted_feedback'
            LOOP
                EXECUTE format('ALTER FUNCTION %s SET search_path = %I, pg_temp', definer, current_schema());
                EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC', definer);
            END LOOP;
        END $feedback_definers$;
        DROP TRIGGER IF EXISTS feedback_redact_deleted ON feedback;
        CREATE TRIGGER feedback_redact_deleted BEFORE DELETE ON feedback
            FOR EACH ROW EXECUTE FUNCTION harness_redact_deleted_feedback();

        -- The instance's Feedback curation provider (unset: no curation runs), a shared service like every auxiliary default.
        ALTER TABLE provider_defaults ADD COLUMN IF NOT EXISTS default_feedback_curation_provider_id uuid;
        DO $feedback_curation_default$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='provider_defaults'::regclass
                AND conname='provider_defaults_feedback_curation_fkey') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_feedback_curation_fkey
                    FOREIGN KEY (default_feedback_curation_provider_id) REFERENCES providers (id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='provider_defaults'::regclass
                AND conname='provider_defaults_private_no_feedback_curation') THEN
                ALTER TABLE provider_defaults ADD CONSTRAINT provider_defaults_private_no_feedback_curation CHECK (
                    owner_user_id IS NULL OR default_feedback_curation_provider_id IS NULL);
            END IF;
        END $feedback_curation_default$;
        """;
}
