using System.Globalization;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Channel chatter projects settled human messages from the owner's multi-user Cloak conversations. Eligibility and
/// state come from the inbox. An actual Sidechat observation is optional.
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
        (EXISTS (SELECT 1 FROM channel_bindings chatter_binding
                JOIN channel_accounts chatter_account ON chatter_account.id=chatter_binding.account_id AND chatter_account.type='cloak'
                WHERE chatter_binding.owner_user_id=c.owner_user_id AND chatter_binding.multi_user AND chatter_binding.conversation_kind='group'
                  AND (chatter_binding.conversation_id=c.id OR EXISTS (
                      SELECT 1 FROM channel_binding_subconversations chatter_post
                      WHERE chatter_post.binding_id=chatter_binding.id AND chatter_post.owner_user_id=c.owner_user_id
                        AND chatter_post.conversation_id=c.id)))
         OR EXISTS (SELECT 1 FROM channel_chatter_history history
                    WHERE history.owner_user_id=c.owner_user_id AND history.conversation_id=c.id)
         OR EXISTS (SELECT 1 FROM channel_inbound_events settled
                    JOIN channel_bindings settled_binding ON settled_binding.id=settled.binding_id
                        AND settled_binding.owner_user_id=settled.owner_user_id AND settled_binding.account_id=settled.account_id
                        AND settled_binding.multi_user AND settled_binding.conversation_kind='group'
                    JOIN channel_accounts settled_account ON settled_account.id=settled.account_id AND settled_account.type='cloak'
                    WHERE settled.owner_user_id=c.owner_user_id AND settled.conversation_id=c.id
                      AND settled.kind='message' AND settled.conversation_kind='group'
                      AND NOT EXISTS (SELECT 1 FROM channel_chatter_history history
                                      WHERE history.event_id=settled.id AND history.owner_user_id=settled.owner_user_id
                                        AND NOT history.retired)
                      AND (settled.status='admitted' OR settled.status='ignored'
                          AND settled.disposition IN ('agent_name_not_present', 'message_deleted'))))
        """;

    // Historical rows carry the conversation selected when scored. An actual inbox stamp is stronger than a binding's
    // current destination. Fallback is for old, unstamped rows on an exact native route, never a different forum post.
    internal const string RouteJoinsSql = """
        LEFT JOIN channel_chatter_history h ON h.event_id=e.id AND h.owner_user_id=e.owner_user_id AND NOT h.retired
        LEFT JOIN channel_bindings b ON b.id=e.binding_id AND b.owner_user_id=e.owner_user_id AND b.account_id=e.account_id
            AND b.multi_user AND b.conversation_kind='group'
        LEFT JOIN channel_accounts a ON a.id=b.account_id AND a.type='cloak'
        LEFT JOIN channel_binding_subconversations p ON p.binding_id=b.id AND p.owner_user_id=e.owner_user_id
            AND p.native_subconversation_id=e.native_thread_id
        """;

    internal const string RoutedConversationSql = """
        COALESCE(h.conversation_id, CASE WHEN a.id IS NOT NULL THEN COALESCE(e.conversation_id, CASE
            WHEN b.native_scope_id IS NOT DISTINCT FROM e.native_scope_id AND b.native_conversation_id=e.native_conversation_id
                 AND b.channel_mode=e.channel_mode AND (e.route_generation IS NULL OR e.route_generation=b.route_generation)
            THEN CASE
                WHEN b.routing_mode='single' AND b.native_thread_id IS NOT DISTINCT FROM e.native_thread_id THEN b.conversation_id
                WHEN b.routing_mode='subconversation' AND b.native_thread_id IS NULL THEN p.conversation_id
            END
        END) END)
        """;

    internal const string SettledSql = """
        (e.status='admitted' OR (e.status='ignored' AND e.disposition IN ('agent_name_not_present', 'message_deleted')))
        """;

    private const string OccurredAtSql = "COALESCE(e.occurred_at, e.created_at)";
    private const string BoundsSql = $"""
        (@after::timestamptz IS NULL OR ({OccurredAtSql}, e.id) > (@after, COALESCE(@after_event, 'ffffffff-ffff-ffff-ffff-ffffffffffff'::uuid)))
        AND (@before::timestamptz IS NULL OR ({OccurredAtSql}, e.id) < (@before, COALESCE(@before_event, '00000000-0000-0000-0000-000000000000'::uuid)))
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
        await using var command = new NpgsqlCommand($"""
            WITH candidates AS (
                SELECT h.event_id AS id FROM channel_chatter_history h
                JOIN channel_inbound_events e ON e.id=h.event_id AND e.owner_user_id=h.owner_user_id
                WHERE h.owner_user_id=@owner AND h.conversation_id=@conversation AND NOT h.retired
                    AND e.kind='message' AND e.conversation_kind='group' AND {SettledSql} AND {BoundsSql}
                UNION
                SELECT e.id FROM channel_inbound_events e WHERE e.owner_user_id=@owner AND e.conversation_id=@conversation
                    AND e.kind='message' AND e.conversation_kind='group' AND {SettledSql} AND {BoundsSql}
                UNION
                SELECT e.id FROM channel_inbound_events e
                WHERE e.owner_user_id=@owner AND e.conversation_id IS NULL AND e.kind='message' AND e.conversation_kind='group'
                    AND {SettledSql} AND {BoundsSql} AND e.binding_id IN (
                    SELECT b.id FROM channel_bindings b
                    WHERE b.owner_user_id=@owner AND b.multi_user AND b.conversation_kind='group'
                      AND (b.conversation_id=@conversation OR EXISTS (
                          SELECT 1 FROM channel_binding_subconversations p
                          WHERE p.binding_id=b.id AND p.owner_user_id=@owner AND p.conversation_id=@conversation)))
            )
            SELECT e.id, {OccurredAtSql} AS occurred_at, e.channel_mode, e.native_user_display_name, e.native_user_name, u.display_name,
                   e.content, e.status, e.context_event_id IS NOT NULL,
                   (SELECT m.id FROM messages m WHERE m.run_id=e.run_id AND m.owner_user_id=e.owner_user_id AND m.role='user'
                    ORDER BY m.created_at, m.id LIMIT 1),
                   e.disposition_detail, h.live_reason, s.model_revision, s.decision, s.score, s.inference_ms
            FROM candidates
            JOIN channel_inbound_events e ON e.id=candidates.id AND e.owner_user_id=@owner
            {RouteJoinsSql}
            LEFT JOIN channel_allowed_users u ON u.binding_id=e.binding_id AND u.owner_user_id=e.owner_user_id AND u.native_user_id=e.native_user_id
            LEFT JOIN channel_sidechat_scores s ON s.event_id=e.id AND s.owner_user_id=e.owner_user_id
                AND s.turn_revision=e.turn_revision AND s.source_mutation_revision=e.source_mutation_revision
            WHERE e.kind='message' AND e.conversation_kind='group' AND {SettledSql}
              AND {RoutedConversationSql}=@conversation AND {BoundsSql}
            ORDER BY occurred_at DESC, e.id DESC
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
        var responded = reader.GetString(7) == "admitted";
        var state = responded ? "admitted" : reader.GetBoolean(8) ? "carried" : "dormant";
        var detail = Text(10);
        var historicReason = Text(11);
        var reason = (responded, detail) switch
        {
            (true, "model" or "audience" or "sidechat") => "model",
            (true, "call" or "native" or "always") => detail,
            (false, "name_mentioned") => "mention",
            (false, "none") => "none",
            _ => (responded, historicReason) switch
            {
                (true, "call" or "native" or "always" or "model") => historicReason,
                (false, "mention") => "mention",
                _ => responded ? "always" : "none",
            },
        };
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
            decision = new { live = responded ? "respond" : "ignore", reason },
            score = Text(12) is { } modelRevision ? new
            {
                modelRevision,
                outcome = reader.GetString(13),
                probability = Number(14),
                inferenceMs = Number(15),
            } : null,
        };
    }
}
