using Npgsql;
using NpgsqlTypes;


/// <summary>
/// Sidechat scoring diagnostics stay with
/// the source generation and contains no transcript or speaker information.
/// </summary>
internal static class VoiceSidechatScoreStore
{
    // A receipt can outlive its claim, payload or route. Bind the audit write to the current source, then retain the
    // first recorded diagnostic for that generation. The event's admission disposition is the authority on retry.
    internal static async Task<bool> RecordAsync(NpgsqlConnection connection, ChannelInboundReceipt receipt,
        VoiceSidechatResult result, bool responded, string? dispositionDetail, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_sidechat_scores (event_id, owner_user_id, turn_revision, source_mutation_revision,
                model_revision, decision, admits, score, inference_ms, responded, disposition_detail)
            SELECT e.id, e.owner_user_id, e.turn_revision, e.source_mutation_revision,
                @model, @decision, @admits, @score, @inference_ms, @responded, @detail
            FROM channel_inbound_events e
            WHERE e.id=@event AND e.owner_user_id=@owner AND e.account_id=@account AND e.binding_id=@binding
                AND e.route_generation=@route AND e.connection_generation=@connection AND e.attempt_count=@attempt
                AND e.turn_revision=@turn AND e.source_mutation_revision=@source
                AND e.kind='message' AND e.channel_mode=@channel_mode AND e.conversation_kind='group'
                AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
                AND e.voice_others_speaking IS NOT DISTINCT FROM @overlap
                AND e.voice_speech_milliseconds IS NOT DISTINCT FROM @speech_milliseconds
                AND e.voice_unstarted_outbox_id IS NOT DISTINCT FROM @unstarted
                AND harness_channel_lineage_current(e.binding_id, e.route_generation, e.connection_generation)
                AND e.status IN ('processing', 'admitted', 'ignored')
            FOR SHARE OF e
            ON CONFLICT (event_id) DO NOTHING;
            """, connection);
        command.Parameters.AddWithValue("event", receipt.Id);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("account", receipt.AccountId);
        command.Parameters.AddWithValue("channel_mode", receipt.ChannelMode);
        command.Parameters.Add("binding", NpgsqlDbType.Uuid).Value = (object?)receipt.BindingId ?? DBNull.Value;
        command.Parameters.Add("route", NpgsqlDbType.Bigint).Value = (object?)receipt.RouteGeneration ?? DBNull.Value;
        command.Parameters.Add("connection", NpgsqlDbType.Bigint).Value = (object?)receipt.ConnectionGeneration ?? DBNull.Value;
        command.Parameters.AddWithValue("attempt", receipt.AttemptCount);
        command.Parameters.AddWithValue("turn", receipt.TurnRevision);
        command.Parameters.AddWithValue("source", receipt.SourceMutationRevision);
        command.Parameters.Add("overlap", NpgsqlDbType.Boolean).Value = (object?)receipt.VoiceOthersSpeaking ?? DBNull.Value;
        command.Parameters.Add("speech_milliseconds", NpgsqlDbType.Integer).Value =
            (object?)receipt.VoiceSpeechMilliseconds ?? DBNull.Value;
        ChannelReplySceneReader.AddUnstartedPlaybackParameter(command, receipt);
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
