internal static class SidechatSchema
{
    // Import the old selection and history once. Inbox dispositions already recorded the actual admitted model route,
    // so that marker takes precedence over a diagnostic row that the background observer has not yet refreshed.
    internal const string RemoveAudienceSql = """
        ALTER TABLE channel_bindings ADD COLUMN sidechat_enabled boolean NOT NULL DEFAULT FALSE;
        UPDATE channel_bindings SET sidechat_enabled=TRUE WHERE audience_threshold IS NOT NULL;
        ALTER TABLE channel_bindings DROP COLUMN audience_threshold;
        ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_sidechat_enabled_check
            CHECK (NOT sidechat_enabled OR multi_user);

        CREATE TABLE channel_chatter_history (
            event_id uuid PRIMARY KEY REFERENCES channel_inbound_events (id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL REFERENCES conversations (id) ON DELETE CASCADE,
            live_reason text NOT NULL CHECK (live_reason IN ('call', 'mention', 'native', 'always', 'model', 'none')),
            retired boolean NOT NULL DEFAULT FALSE
        );
        CREATE INDEX channel_chatter_history_conversation_idx ON channel_chatter_history (owner_user_id, conversation_id, event_id);
        CREATE INDEX channel_inbound_events_chatter_conversation_idx
            ON channel_inbound_events (owner_user_id, conversation_id, (COALESCE(occurred_at, created_at)), id)
            WHERE kind='message' AND conversation_id IS NOT NULL;
        INSERT INTO channel_chatter_history (event_id, owner_user_id, conversation_id, live_reason)
        SELECT s.event_id, s.owner_user_id, s.conversation_id,
            CASE WHEN e.disposition_detail IN ('audience', 'sidechat') THEN 'model'
                WHEN e.status='ignored' AND e.disposition_detail='name_mentioned' THEN 'mention'
                WHEN s.live_reason IN ('audience', 'sidechat') THEN 'model'
                ELSE s.live_reason END
        FROM channel_addressee_scores s JOIN channel_inbound_events e ON e.id=s.event_id;
        DROP TRIGGER IF EXISTS channel_inbound_events_retire_addressee_score ON channel_inbound_events;
        DROP FUNCTION IF EXISTS harness_retire_edited_addressee_score();
        DROP TABLE channel_addressee_scores;
        -- Retire stale observations while retaining an owner-scoped route anchor, so an old page can refresh to empty.
        -- Pruning or a deletion marker still belongs to the conversation where that visible chatter was recorded.
        CREATE FUNCTION harness_retire_edited_chatter_history() RETURNS trigger LANGUAGE plpgsql AS $chatter_retire$
        BEGIN
            UPDATE channel_chatter_history SET retired=TRUE
            WHERE event_id=NEW.id AND owner_user_id=NEW.owner_user_id AND NOT retired;
            RETURN NULL;
        END $chatter_retire$;
        CREATE TRIGGER channel_inbound_events_retire_edited_chatter_history
            AFTER UPDATE OF content, turn_revision ON channel_inbound_events FOR EACH ROW
            WHEN (NEW.content IS NOT NULL AND NEW.disposition IS DISTINCT FROM 'message_deleted'
                AND (NEW.content IS DISTINCT FROM OLD.content OR NEW.turn_revision IS DISTINCT FROM OLD.turn_revision))
            EXECUTE FUNCTION harness_retire_edited_chatter_history();

        ALTER TABLE channel_inbound_events DROP CONSTRAINT channel_inbound_events_disposition_detail_check;
        UPDATE channel_inbound_events SET disposition_detail='model' WHERE disposition_detail IN ('audience', 'sidechat');
        ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_disposition_detail_check
            CHECK (disposition_detail IS NULL OR disposition_detail IN ('call', 'native', 'always', 'model', 'name_mentioned', 'none'));

        ALTER TABLE channel_voice_sidechat_scores DROP CONSTRAINT channel_voice_sidechat_scores_disposition_detail_check;
        ALTER TABLE channel_voice_sidechat_scores RENAME TO channel_sidechat_scores;
        UPDATE channel_sidechat_scores SET disposition_detail='model' WHERE disposition_detail IN ('audience', 'sidechat');
        ALTER TABLE channel_sidechat_scores ADD CONSTRAINT channel_sidechat_scores_disposition_detail_check
            CHECK (disposition_detail IS NULL OR disposition_detail IN ('call', 'native', 'always', 'model', 'name_mentioned', 'none'));
        CREATE OR REPLACE FUNCTION harness_retire_voice_sidechat_score() RETURNS trigger LANGUAGE plpgsql AS $sidechat_retire$
        BEGIN
            DELETE FROM channel_sidechat_scores WHERE event_id=NEW.id AND owner_user_id=NEW.owner_user_id;
            RETURN NULL;
        END $sidechat_retire$;
        -- A new destination changes the scored scene. Stamping the destination for the first time is ordinary admission.
        DROP TRIGGER channel_inbound_events_retire_voice_sidechat_score ON channel_inbound_events;
        CREATE TRIGGER channel_inbound_events_retire_voice_sidechat_score AFTER UPDATE ON channel_inbound_events
            FOR EACH ROW WHEN (NEW.turn_revision IS DISTINCT FROM OLD.turn_revision
                OR NEW.source_mutation_revision IS DISTINCT FROM OLD.source_mutation_revision
                OR NEW.binding_id IS DISTINCT FROM OLD.binding_id
                OR NEW.route_generation IS DISTINCT FROM OLD.route_generation
                OR NEW.connection_generation IS DISTINCT FROM OLD.connection_generation
                OR NEW.voice_others_speaking IS DISTINCT FROM OLD.voice_others_speaking
                OR NEW.voice_speech_milliseconds IS DISTINCT FROM OLD.voice_speech_milliseconds
                OR (OLD.conversation_id IS NOT NULL AND NEW.conversation_id IS NOT NULL
                    AND NEW.conversation_id IS DISTINCT FROM OLD.conversation_id)
                OR (NEW.disposition = 'message_deleted' AND NEW.disposition IS DISTINCT FROM OLD.disposition))
            EXECUTE FUNCTION harness_retire_voice_sidechat_score();
        """;
}

/// <summary>Pre-52 storage shapes retained for upgrades and disposable migration fixtures.</summary>
internal static class LegacyChannelAdmissionSchema
{
    internal const string AudienceThresholdSql = """
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS audience_threshold double precision;
        DO $audience_threshold$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_audience_threshold_check
                CHECK (audience_threshold IS NULL OR (multi_user AND audience_threshold > 0 AND audience_threshold <= 1));
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $audience_threshold$;
        DO $audience_live_reason$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_addressee_scores'::regclass
                AND conname='channel_addressee_scores_live_reason_check' AND pg_get_constraintdef(oid) LIKE '%audience%') THEN
                ALTER TABLE channel_addressee_scores DROP CONSTRAINT IF EXISTS channel_addressee_scores_live_reason_check;
                ALTER TABLE channel_addressee_scores ADD CONSTRAINT channel_addressee_scores_live_reason_check
                    CHECK (live_reason IN ('call', 'mention', 'native', 'always', 'audience', 'none'));
            END IF;
        END $audience_live_reason$;
        """;

    internal const string AudienceDetailSql = """
        DO $audience_detail$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_inbound_events'::regclass
                AND conname='channel_inbound_events_disposition_detail_check' AND pg_get_constraintdef(oid) LIKE '%audience%') THEN
                ALTER TABLE channel_inbound_events DROP CONSTRAINT IF EXISTS channel_inbound_events_disposition_detail_check;
                ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_disposition_detail_check
                    CHECK (disposition_detail IS NULL OR disposition_detail IN ('name_mentioned', 'audience'));
                UPDATE channel_inbound_events e SET disposition_detail='audience'
                FROM channel_addressee_scores s
                WHERE s.event_id=e.id AND s.live_decision='respond' AND s.live_reason='audience' AND e.disposition_detail IS NULL
                    AND e.status IN ('received', 'processing', 'admitted');
            END IF;
        END $audience_detail$;
        """;

    internal const string VoiceScoresSql = """
        CREATE TABLE IF NOT EXISTS channel_voice_sidechat_scores (
            event_id uuid PRIMARY KEY REFERENCES channel_inbound_events (id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            turn_revision integer NOT NULL CHECK (turn_revision >= 0),
            source_mutation_revision bigint NOT NULL CHECK (source_mutation_revision >= 0),
            model_revision text NOT NULL CHECK (model_revision ~ '^[0-9a-f]{40}$'),
            decision text NOT NULL CHECK (decision IN ('question_shortcut', 'reference_guard', 'overlap', 'source_unavailable',
                'outside_continuation', 'timeout', 'scene_unavailable', 'busy', 'scored', 'inference_unavailable')),
            admits boolean NOT NULL,
            score double precision CHECK (score BETWEEN 0 AND 1),
            inference_ms double precision CHECK (inference_ms >= 0 AND inference_ms < 'Infinity'::double precision),
            responded boolean NOT NULL,
            disposition_detail text CHECK (disposition_detail IN ('name_mentioned', 'audience', 'sidechat')),
            decided_at timestamp with time zone NOT NULL DEFAULT clock_timestamp(),
            CHECK ((decision = 'scored' AND score IS NOT NULL AND inference_ms IS NOT NULL)
                OR (decision <> 'scored' AND score IS NULL AND inference_ms IS NULL))
        );
        DO $sidechat_reasons$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_inbound_events'::regclass
                AND conname='channel_inbound_events_disposition_detail_check' AND pg_get_constraintdef(oid) LIKE '%''sidechat''%') THEN
                ALTER TABLE channel_inbound_events DROP CONSTRAINT IF EXISTS channel_inbound_events_disposition_detail_check;
                ALTER TABLE channel_inbound_events ADD CONSTRAINT channel_inbound_events_disposition_detail_check
                    CHECK (disposition_detail IS NULL OR disposition_detail IN ('name_mentioned', 'audience', 'sidechat'));
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_addressee_scores'::regclass
                AND conname='channel_addressee_scores_live_reason_check' AND pg_get_constraintdef(oid) LIKE '%''sidechat''%') THEN
                ALTER TABLE channel_addressee_scores DROP CONSTRAINT IF EXISTS channel_addressee_scores_live_reason_check;
                ALTER TABLE channel_addressee_scores ADD CONSTRAINT channel_addressee_scores_live_reason_check
                    CHECK (live_reason IN ('call', 'mention', 'native', 'always', 'audience', 'sidechat', 'none'));
            END IF;
        END $sidechat_reasons$;
        CREATE OR REPLACE FUNCTION harness_retire_voice_sidechat_score() RETURNS trigger LANGUAGE plpgsql AS $sidechat_retire$
        BEGIN
            DELETE FROM channel_voice_sidechat_scores WHERE event_id=NEW.id AND owner_user_id=NEW.owner_user_id;
            RETURN NULL;
        END $sidechat_retire$;
        """;

    internal const string WeightDigestSql = """
        DO $sidechat_weight_digest$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_voice_sidechat_scores'::regclass
                AND conname='channel_voice_sidechat_scores_model_revision_digest_check') THEN
                ALTER TABLE channel_voice_sidechat_scores DROP CONSTRAINT channel_voice_sidechat_scores_model_revision_check;
                ALTER TABLE channel_voice_sidechat_scores ADD CONSTRAINT channel_voice_sidechat_scores_model_revision_digest_check
                    CHECK (model_revision ~ '^[0-9a-f]{40}([0-9a-f]{24})?$');
            END IF;
        END $sidechat_weight_digest$;
        """;

    internal const string SourceRetirementSql = """
        DROP TRIGGER IF EXISTS channel_inbound_events_retire_voice_sidechat_score ON channel_inbound_events;
        CREATE TRIGGER channel_inbound_events_retire_voice_sidechat_score AFTER UPDATE ON channel_inbound_events
            FOR EACH ROW WHEN (NEW.turn_revision IS DISTINCT FROM OLD.turn_revision
                OR NEW.source_mutation_revision IS DISTINCT FROM OLD.source_mutation_revision
                OR NEW.binding_id IS DISTINCT FROM OLD.binding_id
                OR NEW.route_generation IS DISTINCT FROM OLD.route_generation
                OR NEW.connection_generation IS DISTINCT FROM OLD.connection_generation
                OR NEW.voice_others_speaking IS DISTINCT FROM OLD.voice_others_speaking
                OR NEW.voice_speech_milliseconds IS DISTINCT FROM OLD.voice_speech_milliseconds
                OR (NEW.disposition = 'message_deleted' AND NEW.disposition IS DISTINCT FROM OLD.disposition))
            EXECUTE FUNCTION harness_retire_voice_sidechat_score();
        """;
}
