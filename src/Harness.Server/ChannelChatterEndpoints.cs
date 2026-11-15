using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Channel chatter (docs/api.md "Channel chatter"): the human messages of a multi-user Cloak conversation with how the
/// Audience shadow scored each (ChannelAddresseeShadowWorker), for the transcript's dormant bubbles and score lines.
/// The owner's own conversations only; the rows are theirs under row-level security.
/// </summary>
internal static class ChannelChatterEndpoints
{
    internal const int DefaultLimit = 200;
    internal const int MaximumLimit = 500;

    /// <summary>
    /// Whether conversation <c>c</c> is a multi-user Cloak conversation: a multi-user binding of a Cloak account writes to
    /// it, as its own conversation or as one of its forum posts (subagent children have neither).
    /// </summary>
    internal const string ChatterConversationSql = """
        EXISTS (SELECT 1 FROM channel_bindings chatter_binding
                JOIN channel_accounts chatter_account ON chatter_account.id=chatter_binding.account_id AND chatter_account.type='cloak'
                WHERE chatter_binding.owner_user_id=c.owner_user_id AND chatter_binding.multi_user
                  AND (chatter_binding.conversation_id=c.id OR EXISTS (
                      SELECT 1 FROM channel_binding_subconversations chatter_post
                      WHERE chatter_post.binding_id=chatter_binding.id AND chatter_post.owner_user_id=c.owner_user_id
                        AND chatter_post.conversation_id=c.id)))
        """;

    internal static void MapChannelChatter(this WebApplication app) =>
        app.MapGet("/api/conversations/{conversationId:guid}/channel-chatter", ReadAsync);

    private static bool TryTime(string? value, out DateTime? time)
    {
        time = null;
        if (value is null) return true;
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) return false;
        time = parsed.UtcDateTime;
        return true;
    }

    private static async Task<IResult> ReadAsync(Guid conversationId, string? after, string? before, string? limit,
        Guid? afterEventId, Guid? beforeEventId, HttpContext httpContext, IConfiguration configuration, CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        if (!TryTime(after, out var afterTime) || !TryTime(before, out var beforeTime))
            return Results.BadRequest(new { error = "after and before must be ISO 8601 times." });
        var count = DefaultLimit;
        if (limit is not null && (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out count) || count is < 1 or > MaximumLimit))
            return Results.BadRequest(new { error = $"limit must be an integer from 1 to {MaximumLimit}." });
        if ((afterEventId is not null && afterTime is null) || (beforeEventId is not null && beforeTime is null))
            return Results.BadRequest(new { error = "afterEventId and beforeEventId pair with after and before." });
        var connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, identity.User.Id, cancellationToken);
        await using (var exists = new NpgsqlCommand($"""
            SELECT 1 FROM conversations c WHERE c.id=@conversation AND c.owner_user_id=@owner AND {ChatterConversationSql};
            """, ownerDb.Connection))
        {
            exists.Parameters.AddWithValue("conversation", conversationId);
            exists.Parameters.AddWithValue("owner", identity.User.Id);
            if (await exists.ExecuteScalarAsync(cancellationToken) is null) return ApiErrors.NotFound("conversation");
        }
        // Exclusive bounds; with an event id, the bound is the (time, event id) position, so equal times page exactly.
        await using var command = new NpgsqlCommand("""
            SELECT s.event_id, s.occurred_at, s.channel_mode, e.native_user_display_name, e.native_user_name, u.display_name,
                   e.content, e.status, e.context_event_id IS NOT NULL,
                   (SELECT m.id FROM messages m WHERE m.run_id=e.run_id AND m.owner_user_id=e.owner_user_id AND m.role='user'
                    ORDER BY m.created_at, m.id LIMIT 1),
                   s.release, s.latency_ms, s.error, s.agent_probability, s.unclear, s.to_group, s.people::text,
                   s.live_decision, s.live_reason, s.legacy_decision, s.shadow_decision, s.shadow_reason,
                   s.roster_source, s.present_count, s.active_speakers, s.crowded
            FROM channel_addressee_scores s
            JOIN channel_inbound_events e ON e.id=s.event_id AND e.owner_user_id=s.owner_user_id
            LEFT JOIN channel_allowed_users u ON u.binding_id=s.binding_id AND u.owner_user_id=s.owner_user_id AND u.native_user_id=e.native_user_id
            WHERE s.owner_user_id=@owner AND s.conversation_id=@conversation
              AND (@after::timestamptz IS NULL OR (s.occurred_at, s.event_id) > (@after, COALESCE(@after_event, 'ffffffff-ffff-ffff-ffff-ffffffffffff'::uuid)))
              AND (@before::timestamptz IS NULL OR (s.occurred_at, s.event_id) < (@before, COALESCE(@before_event, '00000000-0000-0000-0000-000000000000'::uuid)))
            ORDER BY s.occurred_at DESC, s.event_id DESC
            LIMIT @limit;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.Add("after", NpgsqlDbType.TimestampTz).Value = (object?)afterTime ?? DBNull.Value;
        command.Parameters.Add("before", NpgsqlDbType.TimestampTz).Value = (object?)beforeTime ?? DBNull.Value;
        command.Parameters.Add("after_event", NpgsqlDbType.Uuid).Value = (object?)afterEventId ?? DBNull.Value;
        command.Parameters.Add("before_event", NpgsqlDbType.Uuid).Value = (object?)beforeEventId ?? DBNull.Value;
        command.Parameters.AddWithValue("limit", count + 1);
        var items = new List<object>();
        var more = false;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (items.Count == count)
            {
                more = true;
                break;
            }
            items.Add(Item(reader));
        }
        return Results.Ok(new { items, hasMoreBefore = more });
    }

    private static object Item(NpgsqlDataReader reader)
    {
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        double? Number(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);
        var state = reader.GetString(7) == "admitted" ? "admitted" : reader.GetBoolean(8) ? "carried" : "dormant";
        var people = new List<ChatterPerson>();
        if (Text(16) is { } json)
            people.AddRange(JsonSerializer.Deserialize<ChatterPerson[]>(json, JsonSerializerOptions.Web) ?? []);
        var error = Text(12);
        return new
        {
            eventId = reader.GetGuid(0),
            occurredAt = reader.GetDateTime(1),
            channelMode = reader.GetString(2),
            // The visible name the speaker had, else the owner's label for them (pruned events keep only the label).
            speaker = ChannelSenderLabel.Sanitize(Text(3)) ?? ChannelSenderLabel.Sanitize(Text(4)) ?? ChannelSenderLabel.Sanitize(Text(5))
                ?? ChannelSenderLabel.UnknownSender,
            text = Text(6),
            state,
            messageId = state == "admitted" && !reader.IsDBNull(9) ? reader.GetGuid(9) : (Guid?)null,
            score = new
            {
                release = reader.GetString(10),
                latencyMs = reader.IsDBNull(11) ? (double?)null : Math.Round(reader.GetFloat(11), 1),
                error,
                agentProbability = Number(13),
                unclear = Number(14),
                toGroup = Number(15),
                top = people.Count == 0 ? null : people.MaxBy(person => person.Probability),
                people,
                decisions = new
                {
                    live = reader.GetString(17),
                    liveReason = reader.GetString(18),
                    legacy = reader.GetString(19),
                    shadow = Text(20),
                    shadowReason = Text(21),
                },
                // Where the people came from and how crowded the room was; null on rows scored before schema 37.
                roster = Text(22) is { } source
                    ? new
                    {
                        source,
                        present = reader.IsDBNull(23) ? (int?)null : reader.GetInt32(23),
                        speakers = reader.GetInt32(24),
                        crowded = reader.GetBoolean(25),
                    }
                    : null,
            },
        };
    }

    private sealed record ChatterPerson(string Label, bool IsAgent, double Probability);
}
