using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The people Audience is offered for a line (docs/channels.md "Audience roster"), besides the agent:
/// <list type="bullet">
/// <item>Voice, presence known: the people in the room at the line's time (<see cref="IChannelVoicePresence"/>), never the
/// bot or the speaker, labelled by their visible names (the binding's lines, else the account's known names, else the
/// owner's allowed-user label); a participant with no name from any of them is left out, never invented. Silent
/// participants qualify after the speakers, at most <see cref="MaxSilentLookups"/> of them (by native id) per line.</item>
/// <item>Voice, presence not known (server started later, bridge down, line older than the timeline): the people who
/// spoke in the binding in the 10 minutes before the line, never the week's regulars.</item>
/// <item>Text: the binding's writers of the week before the line, as since round 26.</item>
/// </list>
/// The line is crowded when more than <see cref="CrowdedPresent"/> people are in the room besides the bot and the speaker,
/// or more than <see cref="CrowdedSpeakers"/> people besides the speaker spoke in the 5 minutes before it: the threshold
/// does not admit then, and the score row says so.
/// </summary>
internal sealed class AudienceRoster
{
    internal const int MaxSilentLookups = 64;
    internal const int DefaultCrowdedPresent = 2 * ChannelAddresseeRequests.MaxOthers;
    internal const int DefaultCrowdedSpeakers = ChannelAddresseeRequests.MaxOthers;

    // Schema 37: where a score's people came from and how crowded its room was; null on rows scored before.
    internal const string SchemaSql = """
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

    private readonly IChannelVoicePresence _presence;

    public AudienceRoster(IChannelVoicePresence presence, IConfiguration configuration)
    {
        _presence = presence;
        CrowdedPresent = Setting(configuration, "CrowdedPresent", DefaultCrowdedPresent, 10_000);
        CrowdedSpeakers = Setting(configuration, "CrowdedSpeakers", DefaultCrowdedSpeakers, 1_000);
    }

    /// <summary><c>Channels:Audience:CrowdedPresent</c>: the most people in the room (besides bot and speaker) that are not crowded.</summary>
    internal int CrowdedPresent { get; }

    /// <summary><c>Channels:Audience:CrowdedSpeakers</c>: the most other speakers in 5 minutes that are not crowded.</summary>
    internal int CrowdedSpeakers { get; }

    private static int Setting(IConfiguration configuration, string name, int fallback, int maximum)
    {
        if (configuration[$"Channels:Audience:{name}"] is not { } raw) return fallback;
        return int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value)
            && value >= 1 && value <= maximum
            ? value : throw new InvalidOperationException($"Channels:Audience:{name} must be between 1 and {maximum}.");
    }

    /// <summary>A voice binding's room, or null (a text binding, or one without a native scope).</summary>
    internal static ChannelVoiceRoom? Room(string channelMode, Guid accountId, Guid stateNamespace, string? scopeId, string conversationId) =>
        channelMode == "voice" && scopeId is not null ? new(accountId, stateNamespace, scopeId, conversationId) : null;

    /// <summary>Native ids compare as the bridge compares them: case and hyphens ignored.</summary>
    internal static string NormalizedId(string nativeUserId) => nativeUserId.Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();

    private sealed record Speaker(string Id, double Recent, long Week, DateTime LastAt, string? Display, string? UserName, string? Allowed)
    {
        internal string? Name => Display ?? UserName ?? Allowed;
    }

    /// <summary>The line's people, where they came from and how crowded the room was.</summary>
    internal async Task<(IReadOnlyList<ShadowHuman> Humans, string Source, ShadowCrowd Crowd)> ReadHumansAsync(NpgsqlConnection connection,
        Guid ownerUserId, Guid bindingId, ChannelAddresseeShadowWorker.Binding binding, string speakerId, DateTime at,
        CancellationToken cancellationToken)
    {
        // The week's speakers with their activity, their last line and the visible name they last had (else the owner's label).
        // A deleted message is no activity, as it is no line of the scene's history (ReadSceneAsync).
        var speakers = new List<Speaker>();
        await using (var command = new NpgsqlCommand("""
            WITH lines AS (
                SELECT e.native_user_id, COALESCE(e.occurred_at, e.created_at) AS at, e.native_user_display_name, e.native_user_name
                FROM channel_inbound_events e
                WHERE e.binding_id=@binding AND e.owner_user_id=@owner AND e.kind='message'
                  AND e.content IS NOT NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
                  AND e.created_at >= @week - interval '1 hour' AND e.created_at < @at + interval '1 hour')
            SELECT l.native_user_id,
                   COALESCE(sum(exp(-extract(epoch FROM (@at - l.at)) / @half_life)) FILTER (WHERE l.at >= @recent), 0),
                   count(*), max(l.at),
                   (array_agg(l.native_user_display_name ORDER BY l.at DESC) FILTER (WHERE l.native_user_display_name IS NOT NULL))[1],
                   (array_agg(l.native_user_name ORDER BY l.at DESC) FILTER (WHERE l.native_user_name IS NOT NULL))[1],
                   (SELECT u.display_name FROM channel_allowed_users u
                    WHERE u.binding_id=@binding AND u.owner_user_id=@owner AND u.native_user_id=l.native_user_id)
            FROM lines l
            WHERE l.at >= @week AND l.at < @at
            GROUP BY l.native_user_id;
            """, connection))
        {
            command.Parameters.AddWithValue("binding", bindingId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("at", NpgsqlDbType.TimestampTz, at);
            command.Parameters.AddWithValue("week", NpgsqlDbType.TimestampTz, at - ChannelAddresseeRequests.WeekWindow);
            command.Parameters.AddWithValue("recent", NpgsqlDbType.TimestampTz, at - ChannelAddresseeRequests.RecentWindow);
            command.Parameters.AddWithValue("half_life", NpgsqlDbType.Double, ChannelAddresseeRequests.RecentHalfLife.TotalSeconds);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
            while (await reader.ReadAsync(cancellationToken))
                speakers.Add(new(reader.GetString(0), reader.GetDouble(1), reader.GetInt64(2), reader.GetDateTime(3), Text(4), Text(5), Text(6)));
        }
        var active = speakers.Count(speaker => speaker.Id != speakerId && speaker.LastAt >= at - ChannelAddresseeRequests.CrowdWindow);
        ShadowHuman Human(Speaker speaker) => new(speaker.Id, ChannelAddresseeRequests.Label(speaker.Name), speaker.Recent, speaker.Week,
            speaker.LastAt, speaker.UserName);

        if (binding.ChannelMode != "voice")
            return ([.. speakers.Select(Human)], AudienceRosterSource.Activity, new(null, active, active > CrowdedSpeakers));
        if (binding.Room is not { } room || _presence.PresentAt(room, at) is not { } present)
            return ([.. speakers.Where(speaker => speaker.LastAt >= at - ChannelAddresseeRequests.RecentSpeakersWindow).Select(Human)],
                AudienceRosterSource.RecentSpeakers, new(null, active, active > CrowdedSpeakers));

        var bot = binding.BotId is { } botId ? NormalizedId(botId) : null;
        var candidates = present.Where(id => id != speakerId && NormalizedId(id) != bot).ToHashSet(StringComparer.Ordinal);
        var spoken = speakers.Where(speaker => candidates.Contains(speaker.Id)).ToDictionary(speaker => speaker.Id, StringComparer.Ordinal);
        var silent = candidates.Where(id => !spoken.ContainsKey(id)).Order(StringComparer.Ordinal).Take(MaxSilentLookups).ToArray();
        var lookups = spoken.Values.Where(speaker => speaker.Name is null).Select(speaker => speaker.Id).Concat(silent).ToArray();
        var known = lookups.Length == 0 ? new Dictionary<string, (string? Display, string? UserName, string? Allowed)>()
            : await ChannelKnownNames.ReadManyAsync(connection, ownerUserId, room.AccountId, room.ScopeId, bindingId, lookups,
                cancellationToken);
        var humans = new List<ShadowHuman>();
        foreach (var speaker in spoken.Values)
        {
            var named = speaker.Name is not null ? speaker
                : known.TryGetValue(speaker.Id, out var names) ? speaker with { Display = names.Display, UserName = names.UserName, Allowed = names.Allowed }
                : speaker;
            if (named.Name is not null) humans.Add(Human(named));
        }
        foreach (var id in silent)
            if (known.TryGetValue(id, out var names) && (names.Display ?? names.UserName ?? names.Allowed) is { } name)
                humans.Add(new(id, ChannelAddresseeRequests.Label(name), 0, 0, null, names.UserName));
        return (humans, AudienceRosterSource.Presence,
            new(candidates.Count, active, candidates.Count > CrowdedPresent || active > CrowdedSpeakers));
    }
}
