// Migration-only definitions for upgrading existing channel history.
internal static class LegacyChannelAddresseeSchema
{
    internal const string ScoresSql = """
        ALTER TABLE channel_inbound_events ADD COLUMN IF NOT EXISTS disposition_detail text;
        DO $disposition_detail$ BEGIN
            ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_disposition_detail_check
                CHECK (disposition_detail IS NULL OR disposition_detail IN ('name_mentioned'));
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $disposition_detail$;
        -- The binding's messages by time: scoring reads a binding's recent speakers and lines.
        CREATE INDEX IF NOT EXISTS channel_inbound_events_binding_time_idx
            ON channel_inbound_events (binding_id, created_at) WHERE kind = 'message';
        CREATE INDEX IF NOT EXISTS channel_voice_outbox_binding_time_idx
            ON channel_voice_outbox (binding_id, created_at);
        CREATE TABLE IF NOT EXISTS channel_addressee_scores (
            event_id uuid PRIMARY KEY REFERENCES channel_inbound_events (id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            binding_id uuid NOT NULL,
            conversation_id uuid NOT NULL REFERENCES conversations (id) ON DELETE CASCADE,
            channel_mode text NOT NULL CHECK (channel_mode IN ('voice', 'text')),
            occurred_at timestamp with time zone NOT NULL,
            scored_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            release text NOT NULL CHECK (char_length(release) BETWEEN 1 AND 40),
            latency_ms real CHECK (latency_ms IS NULL OR latency_ms >= 0),
            agent_probability double precision CHECK (agent_probability IS NULL OR agent_probability BETWEEN 0 AND 1),
            unclear double precision CHECK (unclear IS NULL OR unclear BETWEEN 0 AND 1),
            to_group double precision CHECK (to_group IS NULL OR to_group BETWEEN 0 AND 1),
            -- [{ label, isAgent, probability }] in request order, the agent first; NULL once the event's payload is pruned.
            people jsonb CHECK (people IS NULL OR (jsonb_typeof(people) = 'array' AND jsonb_array_length(people) <= 8)),
            live_decision text NOT NULL CHECK (live_decision IN ('respond', 'ignore')),
            live_reason text NOT NULL CHECK (live_reason IN ('call', 'mention', 'native', 'always', 'none')),
            history_lines smallint NOT NULL CHECK (history_lines BETWEEN 0 AND 4),
            error text CHECK (error IS NULL OR char_length(error) BETWEEN 1 AND 1000),
            -- Until schema 46 the table also held the legacy and shadow decisions (LiveOnlySql).
            CONSTRAINT channel_addressee_scores_answer_check CHECK ((error IS NULL) = (agent_probability IS NOT NULL
                AND unclear IS NOT NULL AND to_group IS NOT NULL AND latency_ms IS NOT NULL))
        );
        CREATE INDEX IF NOT EXISTS channel_addressee_scores_conversation_idx
            ON channel_addressee_scores (conversation_id, occurred_at, event_id);
        """;

    internal const string RosterSql = """
        ALTER TABLE channel_addressee_scores ADD COLUMN IF NOT EXISTS roster_source text,
            ADD COLUMN IF NOT EXISTS present_count integer, ADD COLUMN IF NOT EXISTS active_speakers integer,
            ADD COLUMN IF NOT EXISTS crowded boolean;
        DO $audience_roster$ BEGIN
            ALTER TABLE channel_addressee_scores ADD CONSTRAINT channel_addressee_scores_roster_check CHECK (
                (roster_source IS NULL AND present_count IS NULL AND active_speakers IS NULL AND crowded IS NULL)
                OR (roster_source IN ('presence', 'recent_speakers', 'activity') AND active_speakers >= 0 AND crowded IS NOT NULL
                    AND (present_count IS NOT NULL) = (roster_source = 'presence') AND (present_count IS NULL OR present_count >= 0)));
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $audience_roster$;
        """;

    internal const string RetireSql = """
        CREATE OR REPLACE FUNCTION harness_retire_edited_addressee_score() RETURNS trigger LANGUAGE plpgsql AS $function$
        BEGIN
            IF NEW.content IS NULL OR NEW.disposition = 'message_deleted' THEN
                UPDATE channel_addressee_scores SET people = NULL WHERE event_id = NEW.id AND people IS NOT NULL;
            ELSE
                DELETE FROM channel_addressee_scores WHERE event_id = NEW.id;
            END IF;
            RETURN NULL;
        END $function$;
        DROP TRIGGER IF EXISTS channel_inbound_events_retire_addressee_score ON channel_inbound_events;
        CREATE TRIGGER channel_inbound_events_retire_addressee_score AFTER UPDATE OF content, turn_revision ON channel_inbound_events
            FOR EACH ROW WHEN (NEW.turn_revision IS DISTINCT FROM OLD.turn_revision OR NEW.content IS DISTINCT FROM OLD.content)
            EXECUTE FUNCTION harness_retire_edited_addressee_score();
        -- Rows of messages deleted before schema 38 kept their labels.
        UPDATE channel_addressee_scores s SET people = NULL FROM channel_inbound_events e
            WHERE e.id = s.event_id AND (e.content IS NULL OR e.disposition = 'message_deleted') AND s.people IS NOT NULL;
        """;

    internal const string LiveOnlySql = """
        ALTER TABLE channel_addressee_scores DROP COLUMN IF EXISTS legacy_decision, DROP COLUMN IF EXISTS shadow_decision,
            DROP COLUMN IF EXISTS shadow_reason;
        DO $addressee_error$ BEGIN
            ALTER TABLE channel_addressee_scores ADD CONSTRAINT channel_addressee_scores_answer_check CHECK ((error IS NULL) = (
                agent_probability IS NOT NULL AND unclear IS NOT NULL AND to_group IS NOT NULL AND latency_ms IS NOT NULL));
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $addressee_error$;
        """;
}
