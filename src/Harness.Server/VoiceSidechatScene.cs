using System.Globalization;
using Npgsql;
using NpgsqlTypes;


/// <summary>The model's causal view, separate from the existing Audience guard and shortcut inputs.</summary>
internal sealed record VoiceSidechatScene(VoiceSidechatRequest Request, IReadOnlyList<ShadowLine> History, VoiceSidechatPlayback? Playback)
{
    // Both history sources are bounded by the binding/creation indexes and the replay's lookback. Select the
    // most recent playback before filtering for completion: newer unconfirmed audio must not expose an older
    // completed reply as the latest one. Human context may only use a receipt available when the target arrived.
    private static readonly string SceneSql = $"""
        WITH target AS (
            SELECT e.created_at
            FROM channel_inbound_events e
            WHERE e.id=@event AND e.owner_user_id=@owner AND e.binding_id=@binding AND e.native_user_id=@speaker
              AND e.kind='message' AND e.channel_mode='voice' AND e.conversation_kind='group' AND e.turn_revision=0
              AND e.content=@utterance AND e.disposition IS DISTINCT FROM 'message_deleted'
              AND COALESCE(e.occurred_at, e.created_at)=@at
        ), recent_replies AS MATERIALIZED (
            SELECT o.id, COALESCE(o.first_audio_at, o.completed_at) AS heard_at, o.content, origin.native_user_id AS addressed_to,
                   CASE WHEN o.status='played' AND o.last_error IS NULL AND o.completed_at < @at
                        THEN o.completed_at END AS confirmed_end
            FROM target t
            JOIN channel_voice_outbox o ON o.binding_id=@binding AND o.owner_user_id=@owner
            LEFT JOIN runs r ON r.id=o.source_run_id AND r.owner_user_id=o.owner_user_id
            LEFT JOIN channel_inbound_events origin ON origin.id=COALESCE(r.channel_origin_event_id, o.source_event_id)
                AND origin.owner_user_id=o.owner_user_id AND origin.binding_id=o.binding_id
            WHERE o.source_run_id IS NOT NULL AND o.created_at >= @from - interval '10 minutes' AND o.created_at < @at
              AND (o.first_audio_at < @at OR (o.first_audio_at IS NULL AND o.status='played' AND o.completed_at < @at))
            ORDER BY heard_at DESC, o.id DESC LIMIT 8
        ), earlier_humans AS (
            SELECT e.id, COALESCE(e.occurred_at, e.created_at) AS at, e.native_user_id, e.content
            FROM target t
            JOIN channel_inbound_events e ON e.binding_id=@binding AND e.owner_user_id=@owner
            WHERE e.kind='message' AND e.channel_mode='voice' AND e.conversation_kind='group' AND e.turn_revision=0
              AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
              AND (e.status='admitted' OR (e.status='ignored' AND e.disposition='agent_name_not_present'))
              AND e.created_at >= @from - interval '10 minutes' AND e.created_at <= t.created_at
              AND COALESCE(e.occurred_at, e.created_at) >= @from AND COALESCE(e.occurred_at, e.created_at) < @at
            ORDER BY at DESC, e.id DESC LIMIT 16
        ), history AS (
            SELECT r.id, r.heard_at AS at, 0 AS role_order, NULL::text AS speaker, r.content, r.addressed_to
            FROM recent_replies r
            -- The UTF-8 cap proves the transcript fits the playback renderer's character budget.
            WHERE r.confirmed_end IS NOT NULL AND r.heard_at >= @from AND octet_length(r.content) <= 4000
            UNION ALL
            SELECT h.id, h.at, 1, h.native_user_id, h.content, NULL::text
            FROM earlier_humans h
        ), model_history AS (
            SELECT * FROM history ORDER BY at DESC, role_order DESC, id DESC LIMIT {VoiceSidechatPolicy.HistoryLimit}
        ), latest_playback AS (
            SELECT confirmed_end, addressed_to FROM recent_replies ORDER BY heard_at DESC, id DESC LIMIT 1
        )
        SELECT h.at, h.speaker, h.content, h.addressed_to, p.confirmed_end, p.addressed_to AS playback_addressed_to
        FROM target t
        LEFT JOIN model_history h ON true
        LEFT JOIN latest_playback p ON true
        ORDER BY h.at, h.role_order, h.id;
        """;

    internal static async Task<VoiceSidechatScene?> ReadAsync(NpgsqlConnection connection, Guid owner, Guid binding,
        Guid eventId, ShadowScene reference, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(SceneSql, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("binding", binding);
        command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("speaker", reference.SpeakerNativeUserId);
        command.Parameters.AddWithValue("utterance", reference.Text);
        command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, reference.At);
        command.Parameters.AddWithValue("from", NpgsqlDbType.TimestampTz, reference.At - ChannelAddresseeRequests.VoiceHistoryWindow);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;

        VoiceSidechatPlayback? playback = reader.IsDBNull(4) ? null
            : new(reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetDateTime(4));
        var history = new List<ShadowLine>(VoiceSidechatPolicy.HistoryLimit);
        var lines = new List<VoiceSidechatLine>(VoiceSidechatPolicy.HistoryLimit);
        // Sidechat uses human identity only for equality and per-scene slots. No room identity leaves Harness.
        const string speaker = "h1";
        var aliases = new Dictionary<string, string>(VoiceSidechatPolicy.HistoryLimit + 1, StringComparer.Ordinal)
        {
            [reference.SpeakerNativeUserId] = speaker,
        };
        do
        {
            if (reader.IsDBNull(0)) break;
            var nativeUser = reader.IsDBNull(1) ? null : reader.GetString(1);
            var text = reader.GetString(2);
            history.Add(new(reader.GetDateTime(0), nativeUser, text, reader.IsDBNull(3) ? null : reader.GetString(3)));
            if (nativeUser is null)
            {
                lines.Add(new("a", text, "agent"));
            }
            else
            {
                if (!aliases.TryGetValue(nativeUser, out var alias))
                {
                    alias = "h" + (aliases.Count + 1).ToString(CultureInfo.InvariantCulture);
                    aliases.Add(nativeUser, alias);
                }
                lines.Add(new(alias, text, "human"));
            }
        } while (await reader.ReadAsync(cancellationToken));

        bool? alone = reference.RosterSource == AudienceRosterSource.Presence && reference.CrowdOrNone.Present is { } present
            ? present == 0 : null;
        return new(new(reference.AgentName, speaker, reference.Text, lines, alone), history, playback);
    }
}
