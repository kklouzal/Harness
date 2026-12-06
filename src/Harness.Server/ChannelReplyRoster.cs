using Npgsql;
using NpgsqlTypes;

/// <summary>The presence and recent activity limits shared by the channel reply rules.</summary>
internal sealed class ChannelReplyRoster
{
    internal const int DefaultCrowdedPresent = 14;
    internal const int DefaultCrowdedSpeakers = 7;
    private readonly IChannelVoicePresence _presence;

    public ChannelReplyRoster(IChannelVoicePresence presence, IConfiguration configuration)
    {
        _presence = presence;
        CrowdedPresent = Setting(configuration, "CrowdedPresent", DefaultCrowdedPresent, 10_000);
        CrowdedSpeakers = Setting(configuration, "CrowdedSpeakers", DefaultCrowdedSpeakers, 1_000);
    }

    internal int CrowdedPresent { get; }
    internal int CrowdedSpeakers { get; }

    private static int Setting(IConfiguration configuration, string name, int fallback, int maximum)
    {
        if (configuration[$"Channels:Sidechat:{name}"] is not { } raw) return fallback;
        return int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            && value >= 1 && value <= maximum
            ? value : throw new InvalidOperationException($"Channels:Sidechat:{name} must be between 1 and {maximum}.");
    }

    internal static ChannelVoiceRoom? Room(string channelMode, Guid accountId, Guid stateNamespace, string? scopeId, string conversationId) =>
        channelMode == "voice" && scopeId is not null ? new(accountId, stateNamespace, scopeId, conversationId) : null;

    /// <summary>Native ids compare as the bridge compares them: case and hyphens ignored.</summary>
    internal static string NormalizedId(string nativeUserId) => nativeUserId.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

    internal async Task<(string Source, ShadowCrowd Crowd)> ReadCrowdAsync(NpgsqlConnection connection,
        Guid ownerUserId, Guid bindingId, ChannelReplySceneReader.Binding binding, string speakerId, DateTime at,
        CancellationToken cancellationToken, ChannelInboundReceipt? voiceReceipt = null)
    {
        var voiceScope = binding.ChannelMode == "voice" ? $"AND {ChannelReplySceneReader.VoiceHumanScopeSql}" : "";
        await using var command = new NpgsqlCommand($"""
            SELECT count(DISTINCT e.native_user_id)::integer
            FROM channel_inbound_events e
            WHERE e.binding_id=@binding AND e.owner_user_id=@owner AND e.kind='message'
              AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
              AND e.native_user_id <> @speaker
              AND e.created_at >= @at - interval '7 days 1 hour' AND e.created_at < @at + interval '1 hour'
              AND COALESCE(e.occurred_at, e.created_at) >= @at - interval '5 minutes'
              AND COALESCE(e.occurred_at, e.created_at) < @at
              {voiceScope};
            """, connection);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("speaker", speakerId);
        command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, at);
        if (binding.ChannelMode == "voice")
            ChannelReplySceneReader.AddVoiceScopeParameters(command,
                voiceReceipt ?? throw new ArgumentNullException(nameof(voiceReceipt)), binding.ConversationId);
        var active = (int)(await command.ExecuteScalarAsync(cancellationToken))!;

        if (binding.ChannelMode != "voice")
            return (ChannelReplyRosterSource.Activity, new(null, active, active > CrowdedSpeakers));
        if (binding.Room is not { } room || _presence.PresentAt(room, at) is not { } present)
            return (ChannelReplyRosterSource.RecentSpeakers, new(null, active, active > CrowdedSpeakers));

        var bot = binding.BotId is { } botId ? NormalizedId(botId) : null;
        var others = present.Count(id => id != speakerId && NormalizedId(id) != bot);
        return (ChannelReplyRosterSource.Presence, new(others, active, others > CrowdedPresent || active > CrowdedSpeakers, present));
    }
}
