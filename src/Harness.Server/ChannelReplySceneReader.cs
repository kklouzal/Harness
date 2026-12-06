using Npgsql;
using NpgsqlTypes;

/// <summary>Source of the model's crowd observation.</summary>
internal static class ChannelReplyRosterSource
{
    /// <summary>Voice: the people in the room at the line's time, from the presence timeline.</summary>
    internal const string Presence = "presence";
    /// <summary>Voice, presence not known for the line's time: prior speaking activity.</summary>
    internal const string RecentSpeakers = "recent_speakers";
    /// <summary>Text: prior messages in the binding.</summary>
    internal const string Activity = "activity";
}

/// <summary>
/// How crowded the line's room was: <see cref="Present"/> people in the room besides the bot and the speaker (null when
/// presence is not known), <see cref="Speakers"/> people besides the speaker who spoke in the 5 minutes before the line,
/// and whether either passed its limit (<see cref="ChannelReplyRoster"/>).
/// </summary>
internal sealed record ShadowCrowd(int? Present, int Speakers, bool Crowded, IReadOnlySet<string>? PresentUserIds = null)
{
    internal static readonly ShadowCrowd None = new(null, 0, false);
}

/// <summary>
/// An earlier line of the binding: a human's (<see cref="NativeUserId"/>) or the agent's reply (null), with the human
/// whose message triggered that reply (<see cref="TriggeredBy"/>).
/// </summary>
internal sealed record ShadowLine(DateTime At, string? NativeUserId, string Text, string? TriggeredBy = null);

/// <summary>
/// The agent's last reply before the line: whom it answered, when it ended (playback end, or sent; a voice reply still
/// playing ends at the line), when it began (playback start, or sent) and whether it ended with a question.
/// </summary>
internal sealed record ShadowReply(string? TriggeredBy, DateTime EndedAt, DateTime? StartedAt = null, bool AskedQuestion = false)
{
    /// <summary>Whether a reply's text ends with a question mark (after trailing space, quotes and emphasis marks).</summary>
    internal static bool AsksQuestion(string text) => text.TrimEnd().TrimEnd('"', '\'', '*').EndsWith('?');
}

/// <summary>Everything one score reads, from the database or a test (<c>AgentGender</c>: the agent's, not set when null).</summary>
internal sealed record ShadowScene(
    string ChannelMode, string AgentName, string SpeakerNativeUserId, string Text, DateTime At,
    IReadOnlyList<ShadowLine> Earlier, ShadowReply? LastReply,
    string RosterSource = ChannelReplyRosterSource.Activity, ShadowCrowd? Crowd = null, string? AgentGender = null)
{
    internal ShadowCrowd CrowdOrNone => Crowd ?? ShadowCrowd.None;
}

/// <summary>Reads the committed context used for a channel reply decision.</summary>
internal static class ChannelReplySceneReader
{
    internal static readonly TimeSpan VoiceHistoryWindow = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan TextHistoryWindow = TimeSpan.FromMinutes(10);

    // Older ignored voice receipts could lack a conversation stamp. Their receipt time cannot predate
    // the current conversation. A conversation with no creation time predates managed rotation.
    internal const string VoiceHumanScopeSql = """
        e.channel_mode='voice' AND e.conversation_kind='group'
        AND e.route_generation=@route AND e.connection_generation=@connection
        AND (e.conversation_id=@conversation OR (e.conversation_id IS NULL AND e.created_at >= (
            SELECT COALESCE(c.created_at, '-infinity'::timestamptz) FROM conversations c
            WHERE c.id=@conversation AND c.owner_user_id=@owner)))
        """;

    internal static void AddVoiceScopeParameters(NpgsqlCommand command, ChannelInboundReceipt receipt, Guid conversationId)
    {
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.Add("route", NpgsqlDbType.Bigint).Value = (object?)receipt.RouteGeneration ?? DBNull.Value;
        command.Parameters.Add("connection", NpgsqlDbType.Bigint).Value = (object?)receipt.ConnectionGeneration ?? DBNull.Value;
    }

    // Only this receipt's witnessed first handoff can be excluded. All earlier and unrelated deliveries
    // retain their original interruption and continuation semantics, including uncertain playbacks.
    internal const string MightHaveStartedSql = "o.id IS DISTINCT FROM @unstarted";
    internal static void AddUnstartedPlaybackParameter(NpgsqlCommand command, ChannelInboundReceipt receipt) =>
        command.Parameters.Add("unstarted", NpgsqlDbType.Uuid).Value = (object?)receipt.VoiceUnstartedOutboxId ?? DBNull.Value;

    internal sealed record Binding(string ChannelMode, string AgentName, Guid ConversationId, string? BotId,
        ChannelVoiceRoom? Room = null, string? AgentGender = null);

    internal static async Task<ShadowScene> ReadVoiceSceneAsync(NpgsqlConnection connection, ChannelReplyRoster roster,
        Guid bindingId, Binding binding, ChannelInboundReceipt receipt, string content, DateTime at, CancellationToken cancellationToken)
    {
        var (source, crowd) = await roster.ReadCrowdAsync(connection, receipt.OwnerUserId, bindingId, binding, receipt.NativeUserId, at,
            cancellationToken, voiceReceipt: receipt);
        // The window's lines: humans' admitted and unaddressed messages and the agent's replies, each reply with the human
        // whose message started its run.
        var earlier = new List<ShadowLine>();
        ShadowReply? lastReply = null;
        // Voice: a reply whose audio started before the line, played or still playing (scoring follows the line's decision
        // within seconds, often while the reply still plays); one still playing has not ended, so it ends at the line. One
        // whose playback was lost (indeterminate by recovery, no completion) ended at the latest when recovery settled it.
        await using (var command = new NpgsqlCommand($"""
            SELECT COALESCE(e.occurred_at, e.created_at), e.native_user_id, e.content
            FROM channel_inbound_events e
            WHERE e.binding_id=@binding AND e.owner_user_id=@owner AND e.kind='message' AND e.id<>@event
              AND {VoiceHumanScopeSql}
              AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
              AND (e.status='admitted' OR (e.status='ignored' AND e.disposition='agent_name_not_present'))
              AND e.created_at >= @from - interval '10 minutes' AND e.created_at < @at + interval '10 minutes'
              AND COALESCE(e.occurred_at, e.created_at) >= @from AND COALESCE(e.occurred_at, e.created_at) < @at
            ORDER BY 1 DESC, e.id DESC LIMIT 16;
            SELECT COALESCE(o.first_audio_at, o.completed_at),
                   timing.ended_at,
                   CASE WHEN r.conversation_id=@conversation THEN o.content END, origin.native_user_id,
                   o.status='played' AND o.last_error IS NULL AND o.completed_at < @at
            FROM channel_voice_outbox o
            JOIN runs r ON r.id=o.source_run_id AND r.owner_user_id=o.owner_user_id
            LEFT JOIN channel_inbound_events origin ON origin.id=COALESCE(r.channel_origin_event_id, o.source_event_id)
              AND origin.owner_user_id=o.owner_user_id AND origin.binding_id=o.binding_id AND r.conversation_id=@conversation
            CROSS JOIN LATERAL (
                SELECT COALESCE(o.completed_at, CASE WHEN o.status='indeterminate' THEN LEAST(o.updated_at, @at) END, @at) AS ended_at
            ) timing
            WHERE o.binding_id=@binding AND o.owner_user_id=@owner AND {MightHaveStartedSql}
              AND o.route_generation=@route AND o.connection_generation=@connection
              -- Start fresh can leave existing audio playing in this same room after its run has ended.
              AND (r.conversation_id=@conversation OR timing.ended_at >= @at)
              AND (o.status='played' AND o.completed_at IS NOT NULL OR o.status IN ('playing', 'indeterminate') AND o.first_audio_at IS NOT NULL)
              AND o.created_at >= @from - interval '10 minutes' AND o.created_at < @at
              AND COALESCE(o.first_audio_at, o.completed_at) < @at
            ORDER BY 1 DESC, o.id DESC LIMIT 8;
            """, connection))
        {
            command.Parameters.AddWithValue("binding", bindingId);
            command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
            command.Parameters.AddWithValue("event", receipt.Id);
            AddVoiceScopeParameters(command, receipt, binding.ConversationId);
            AddUnstartedPlaybackParameter(command, receipt);
            command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, at);
            command.Parameters.AddWithValue("from", NpgsqlDbType.TimestampTz, at - VoiceHistoryWindow);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                earlier.Add(new(reader.GetDateTime(0), reader.GetString(1), reader.GetString(2)));
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var trigger = reader.IsDBNull(3) ? null : reader.GetString(3);
                var text = reader.IsDBNull(2) ? null : reader.GetString(2);
                if (text is not null) earlier.Add(new(reader.GetDateTime(0), null, text, trigger));
                // A stop or uncertain handoff can still guard against interruption, but cannot attest a heard question.
                lastReply ??= new(trigger, reader.GetDateTime(1), reader.GetDateTime(0),
                    text is not null && reader.GetBoolean(4) && ShadowReply.AsksQuestion(text));
            }
        }
        return new(binding.ChannelMode, binding.AgentName, receipt.NativeUserId, content, at, earlier, lastReply, source, crowd, binding.AgentGender);
    }

}
