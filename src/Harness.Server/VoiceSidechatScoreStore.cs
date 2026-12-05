using Npgsql;
using NpgsqlTypes;


/// <summary>
/// Sidechat's decision has a different score contract from Audience's participant probabilities. The audit stays with
/// the source generation and contains no transcript or speaker information.
/// </summary>
internal static class VoiceSidechatScoreStore
{
    internal const string SchemaSql = """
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

    // The original classifier records its 40-hex release. A scorer pinned to a SHA-256 artifact records the full
    // 64-hex digest, without discarding the identity of any existing decision.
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

    // A receipt can outlive its claim, payload or route. Bind the audit write to the current source, then retain the
    // first recorded diagnostic for that generation. The event's admission disposition is the authority on retry.
    internal static async Task<bool> RecordAsync(NpgsqlConnection connection, ChannelInboundReceipt receipt,
        VoiceSidechatResult result, bool responded, string? dispositionDetail, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_voice_sidechat_scores (event_id, owner_user_id, turn_revision, source_mutation_revision,
                model_revision, decision, admits, score, inference_ms, responded, disposition_detail)
            SELECT e.id, e.owner_user_id, e.turn_revision, e.source_mutation_revision,
                @model, @decision, @admits, @score, @inference_ms, @responded, @detail
            FROM channel_inbound_events e
            WHERE e.id=@event AND e.owner_user_id=@owner AND e.account_id=@account AND e.binding_id=@binding
                AND e.route_generation=@route AND e.connection_generation=@connection AND e.attempt_count=@attempt
                AND e.turn_revision=@turn AND e.source_mutation_revision=@source
                AND e.kind='message' AND e.channel_mode='voice' AND e.conversation_kind='group'
                AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
                AND e.voice_others_speaking=@overlap
                AND e.voice_speech_milliseconds IS NOT DISTINCT FROM @speech_milliseconds
                AND harness_channel_lineage_current(e.binding_id, e.route_generation, e.connection_generation)
                AND e.status IN ('processing', 'admitted', 'ignored')
            FOR SHARE OF e
            ON CONFLICT (event_id) DO NOTHING;
            """, connection);
        command.Parameters.AddWithValue("event", receipt.Id);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("account", receipt.AccountId);
        command.Parameters.Add("binding", NpgsqlDbType.Uuid).Value = (object?)receipt.BindingId ?? DBNull.Value;
        command.Parameters.Add("route", NpgsqlDbType.Bigint).Value = (object?)receipt.RouteGeneration ?? DBNull.Value;
        command.Parameters.Add("connection", NpgsqlDbType.Bigint).Value = (object?)receipt.ConnectionGeneration ?? DBNull.Value;
        command.Parameters.AddWithValue("attempt", receipt.AttemptCount);
        command.Parameters.AddWithValue("turn", receipt.TurnRevision);
        command.Parameters.AddWithValue("source", receipt.SourceMutationRevision);
        command.Parameters.Add("overlap", NpgsqlDbType.Boolean).Value = (object?)receipt.VoiceOthersSpeaking ?? DBNull.Value;
        command.Parameters.Add("speech_milliseconds", NpgsqlDbType.Integer).Value =
            (object?)receipt.VoiceSpeechMilliseconds ?? DBNull.Value;
        command.Parameters.AddWithValue("model", result.ModelRevision);
        command.Parameters.AddWithValue("decision", result.Decision);
        command.Parameters.AddWithValue("admits", result.Admits);
        command.Parameters.Add("score", NpgsqlDbType.Double).Value = (object?)result.Score ?? DBNull.Value;
        command.Parameters.Add("inference_ms", NpgsqlDbType.Double).Value = (object?)result.InferenceMs ?? DBNull.Value;
        command.Parameters.AddWithValue("responded", responded);
        ChannelInboxStore.AddNullableText(command, "detail", dispositionDetail);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }
}
