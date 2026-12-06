using Npgsql;
using NpgsqlTypes;

/// <summary>Source of the model's crowd observation.</summary>
internal static class AudienceRosterSource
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
/// and whether either passed its limit (<see cref="AudienceRoster"/>).
/// </summary>
internal sealed record ShadowCrowd(int? Present, int Speakers, bool Crowded)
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
    string RosterSource = AudienceRosterSource.Activity, ShadowCrowd? Crowd = null, string? AgentGender = null)
{
    internal ShadowCrowd CrowdOrNone => Crowd ?? ShadowCrowd.None;
}

/// <summary>Reads the committed context used for a channel reply decision.</summary>
internal static class ChannelReplySceneReader
{
    internal static readonly TimeSpan VoiceHistoryWindow = TimeSpan.FromSeconds(120);
    internal static readonly TimeSpan TextHistoryWindow = TimeSpan.FromMinutes(10);

    internal sealed record Binding(string ChannelMode, string AgentName, Guid ConversationId, string? BotId,
        ChannelVoiceRoom? Room = null, string? AgentGender = null);

    internal static async Task<ShadowScene> ReadSceneAsync(NpgsqlConnection connection, AudienceRoster roster, Guid ownerUserId,
        Guid bindingId, Binding binding, Guid eventId, string nativeUserId, string content, DateTime at, CancellationToken cancellationToken)
    {
        var (source, crowd) = await roster.ReadCrowdAsync(connection, ownerUserId, bindingId, binding, nativeUserId, at,
            cancellationToken);
        // The window's lines: humans' admitted and unaddressed messages and the agent's replies, each reply with the human
        // whose message started its run.
        var window = binding.ChannelMode == "voice" ? VoiceHistoryWindow : TextHistoryWindow;
        var earlier = new List<ShadowLine>();
        ShadowReply? lastReply = null;
        // Voice: a reply whose audio started before the line, played or still playing (scoring follows the line's decision
        // within seconds, often while the reply still plays); one still playing has not ended, so it ends at the line. One
        // whose playback was lost (indeterminate by recovery, no completion) ended at the latest when recovery settled it.
        var replies = binding.ChannelMode == "voice"
            ? """
              SELECT COALESCE(o.first_audio_at, o.completed_at),
                     COALESCE(o.completed_at, CASE WHEN o.status='indeterminate' THEN LEAST(o.updated_at, @at) END, @at),
                     o.content, origin.native_user_id
              FROM channel_voice_outbox o
              LEFT JOIN runs r ON r.id=o.source_run_id AND r.owner_user_id=o.owner_user_id
              LEFT JOIN channel_inbound_events origin ON origin.id=COALESCE(r.channel_origin_event_id, o.source_event_id)
                AND origin.owner_user_id=o.owner_user_id
              WHERE o.binding_id=@binding AND o.owner_user_id=@owner AND o.source_run_id IS NOT NULL
                AND (o.status='played' AND o.completed_at IS NOT NULL OR o.status IN ('playing', 'indeterminate') AND o.first_audio_at IS NOT NULL)
                AND o.created_at >= @from - interval '10 minutes' AND o.created_at < @at
                AND COALESCE(o.first_audio_at, o.completed_at) < @at
              ORDER BY 1 DESC LIMIT 8
              """
            : """
              SELECT o.dispatched_at, o.dispatched_at, o.content, origin.native_user_id
              FROM channel_inbound_events source
              JOIN channel_outbox o ON o.source_event_id=source.id AND o.owner_user_id=source.owner_user_id
              LEFT JOIN runs r ON r.id=o.source_run_id AND r.owner_user_id=o.owner_user_id
              LEFT JOIN channel_inbound_events origin ON origin.id=COALESCE(r.channel_origin_event_id, o.source_event_id)
                AND origin.owner_user_id=o.owner_user_id
              WHERE source.binding_id=@binding AND source.owner_user_id=@owner AND source.kind='message'
                AND source.created_at >= @from - interval '1 hour' AND source.created_at < @at
                AND o.status='sent' AND o.source_run_id IS NOT NULL AND o.dispatched_at IS NOT NULL AND o.dispatched_at < @at
              ORDER BY 1 DESC LIMIT 8
              """;
        await using (var command = new NpgsqlCommand($"""
            SELECT COALESCE(e.occurred_at, e.created_at), e.native_user_id, e.content
            FROM channel_inbound_events e
            WHERE e.binding_id=@binding AND e.owner_user_id=@owner AND e.kind='message' AND e.id<>@event
              AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
              AND (e.status='admitted' OR (e.status='ignored' AND e.disposition='agent_name_not_present'))
              AND e.created_at >= @from - interval '10 minutes' AND e.created_at < @at + interval '10 minutes'
              AND COALESCE(e.occurred_at, e.created_at) >= @from AND COALESCE(e.occurred_at, e.created_at) < @at
            ORDER BY 1 DESC LIMIT 16;
            {replies};
            """, connection))
        {
            command.Parameters.AddWithValue("binding", bindingId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("event", eventId);
            command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, at);
            command.Parameters.AddWithValue("from", NpgsqlDbType.TimestampTz, at - window);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                earlier.Add(new(reader.GetDateTime(0), reader.GetString(1), reader.GetString(2)));
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var trigger = reader.IsDBNull(3) ? null : reader.GetString(3);
                earlier.Add(new(reader.GetDateTime(0), null, reader.GetString(2), trigger));
                lastReply ??= new(trigger, reader.GetDateTime(1), reader.GetDateTime(0), ShadowReply.AsksQuestion(reader.GetString(2)));
            }
        }
        return new(binding.ChannelMode, binding.AgentName, nativeUserId, content, at, earlier, lastReply, source, crowd, binding.AgentGender);
    }

}
