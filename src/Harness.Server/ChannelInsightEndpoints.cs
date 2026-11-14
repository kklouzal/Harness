using Npgsql;

// Read models the web uses beside channel management: which of the caller's conversations a channel is bound to (the
// Chat badge), and the failed work behind the Channels page's counts, which the caller can dismiss.
internal static class ChannelInsightEndpoints
{
    internal const int MaximumConversations = 5_000;
    internal const int MaximumFailures = 50;

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/channel-bindings/conversations", ReadConversationsAsync).RequireAdministrator();
        endpoints.MapGet("/api/channel-bindings/{bindingId:guid}/voice/activity", ReadVoiceActivityAsync).RequireAdministrator();
        endpoints.MapGet("/api/channel-accounts/{accountId:guid}/failures", ReadFailuresAsync).RequireAdministrator();
        endpoints.MapPost("/api/channel-accounts/{accountId:guid}/failures/dismiss", DismissFailuresAsync).RequireAdministrator();
    }

    private static string ConnectionString(IConfiguration configuration) => configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    // Every conversation one of the caller's bindings writes to: the binding's own (kind "channel", or "template" for a
    // forum, whose own conversation only holds the defaults of new posts) and each forum post's ("post").
    private static async Task<IResult> ReadConversationsAsync(HttpContext httpContext, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        await using var ownerDb = await OwnerDb.ScopeAsync(ConnectionString(configuration), identity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT b.conversation_id, b.id, b.display_name, a.type, b.channel_mode,
                   CASE WHEN b.routing_mode='subconversation' THEN 'template' ELSE 'channel' END
            FROM channel_bindings b JOIN channel_accounts a ON a.id=b.account_id
            WHERE b.owner_user_id=@owner
            UNION ALL
            SELECT sc.conversation_id, b.id, b.display_name, a.type, b.channel_mode, 'post'
            FROM channel_binding_subconversations sc
            JOIN channel_bindings b ON b.id=sc.binding_id AND b.owner_user_id=sc.owner_user_id
            JOIN channel_accounts a ON a.id=b.account_id
            WHERE sc.owner_user_id=@owner
            LIMIT {MaximumConversations};
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        var conversations = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            conversations.Add(new
            {
                conversationId = reader.GetGuid(0),
                bindingId = reader.GetGuid(1),
                bindingName = reader.GetString(2),
                channelType = reader.GetString(3),
                channelMode = reader.GetString(4),
                kind = reader.GetString(5)
            });
        return Results.Ok(new { conversations });
    }

    internal const int MaximumVoiceActivity = 40;

    /// <summary>
    /// What became of one utterance or reply, from the voice activity log's outcome and, for speech that was sent on, its
    /// inbound event: the words an Administrator needs to see why the bot did or did not answer. No transcript text.
    /// </summary>
    internal static (string Outcome, string? Reason) VoiceOutcome(string kind, string? logged, string? eventStatus, string? eventDisposition, bool hasRun,
        string? dispositionDetail = null)
    {
        if (kind == "agent_speech")
            return logged switch
            {
                "played" => ("spoken", null),
                "stopped" => ("stopped", null),
                "failed" => ("speech_failed", null),
                { } skipped when skipped.StartsWith("skipped_", StringComparison.Ordinal) => ("not_spoken", skipped["skipped_".Length..]),
                { } interrupted when interrupted.StartsWith("interrupted_", StringComparison.Ordinal) => ("interrupted", interrupted["interrupted_".Length..]),
                _ => ("unknown", logged)
            };
        return logged switch
        {
            // The name was said but not as a call ("tell Claudia"): reason name_mentioned.
            "sent_to_agent" => eventDisposition == "agent_name_not_present" ? ("name_not_said", dispositionDetail)
                : hasRun || eventStatus == "admitted" ? ("answered", null)
                : eventStatus is "received" or "processing" ? ("waiting", null)
                : eventStatus is null ? ("sent", null)
                : ("not_answered", eventDisposition),
            "room_context" => ("not_allowed", null),
            "stop_word" => ("stop_word", null),
            "no_speech" => ("no_speech", null),
            "failed" => ("transcription_failed", null),
            { } dropped when dropped.StartsWith("dropped_", StringComparison.Ordinal) => ("dropped", dropped["dropped_".Length..]),
            _ => ("unknown", logged)
        };
    }

    // The last utterances and replies in the caller's voice binding's room, newest first (channel_voice_activity, 30 days).
    private static async Task<IResult> ReadVoiceActivityAsync(Guid bindingId, HttpContext httpContext, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        await using var ownerDb = await OwnerDb.ScopeAsync(ConnectionString(configuration), identity.User.Id, cancellationToken);
        await using (var exists = new NpgsqlCommand(
            "SELECT 1 FROM channel_bindings WHERE id=@binding AND owner_user_id=@owner AND channel_mode='voice'", ownerDb.Connection))
        {
            exists.Parameters.AddWithValue("binding", bindingId);
            exists.Parameters.AddWithValue("owner", identity.User.Id);
            if (await exists.ExecuteScalarAsync(cancellationToken) is null) return ApiErrors.NotFound("channel binding");
        }
        await using var command = new NpgsqlCommand($"""
            SELECT v.id, v.kind, v.occurred_at, v.ended_at, v.detail::text, e.status, e.disposition, e.run_id IS NOT NULL,
                   COALESCE(NULLIF(btrim(e.native_user_display_name), ''), u.display_name), e.disposition_detail
            FROM channel_bindings b
            JOIN channel_voice_activity v
              ON v.account_id=b.account_id AND v.owner_user_id=b.owner_user_id
             AND v.native_scope_id IS NOT DISTINCT FROM b.native_scope_id
             AND v.native_conversation_id=b.native_conversation_id
            LEFT JOIN channel_inbound_events e
              ON e.account_id=v.account_id AND e.event_key=v.native_message_id AND e.owner_user_id=v.owner_user_id
            LEFT JOIN channel_allowed_users u
              ON u.binding_id=b.id AND u.owner_user_id=b.owner_user_id AND u.native_user_id=v.native_user_id
            WHERE b.id=@binding AND b.owner_user_id=@owner AND v.kind IN ('utterance','agent_speech')
            ORDER BY v.occurred_at DESC, v.id
            LIMIT {MaximumVoiceActivity};
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        var activity = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            using var detail = System.Text.Json.JsonDocument.Parse(reader.GetString(4));
            long? Number(string name) => detail.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
            var kind = reader.GetString(1);
            var (outcome, reason) = VoiceOutcome(kind,
                detail.RootElement.TryGetProperty("outcome", out var logged) && logged.ValueKind == System.Text.Json.JsonValueKind.String ? logged.GetString() : null,
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetBoolean(7),
                reader.IsDBNull(9) ? null : reader.GetString(9));
            activity.Add(new
            {
                id = reader.GetGuid(0),
                kind,
                at = reader.GetDateTime(2),
                endedAt = reader.IsDBNull(3) ? (DateTime?)null : reader.GetDateTime(3),
                // The visible name the speaker had, else the owner's label for them; never an ID.
                speaker = kind == "utterance" && !reader.IsDBNull(8) ? reader.GetString(8) : null,
                outcome,
                reason,
                transcriptionMs = kind == "utterance" ? Number("sttMs") : null,
                quietWaitMs = kind == "agent_speech" ? Number("deadAirWaitMs") : null,
                synthesisMs = kind == "agent_speech" ? Number("synthesisMs") : null,
                // A reply spoken in parts (docs/channels.md#incremental-speech): how many, and the silence between them.
                parts = kind == "agent_speech" ? Number("chunksPlayed") : null,
                longestPauseMs = kind == "agent_speech" ? Number("pauseMaxMs") : null,
                audiblePauses = kind == "agent_speech" ? Number("audiblePauses") : null
            });
        }
        await reader.DisposeAsync();
        // Over the whole log of the room (its retention): of the replies spoken in more than one part, how many had a
        // pause between two of them long enough to hear (ChannelVoiceOutboxWorker.AudiblePauseMs).
        await using var pauses = new NpgsqlCommand("""
            SELECT count(*) FILTER (WHERE parts > 1), count(*) FILTER (WHERE parts > 1 AND audible > 0)
            FROM (
                SELECT CASE WHEN jsonb_typeof(v.detail->'chunksPlayed')='number' THEN (v.detail->>'chunksPlayed')::numeric END AS parts,
                       CASE WHEN jsonb_typeof(v.detail->'audiblePauses')='number' THEN (v.detail->>'audiblePauses')::numeric END AS audible
                FROM channel_bindings b
                JOIN channel_voice_activity v
                  ON v.account_id=b.account_id AND v.owner_user_id=b.owner_user_id
                 AND v.native_scope_id IS NOT DISTINCT FROM b.native_scope_id
                 AND v.native_conversation_id=b.native_conversation_id
                WHERE b.id=@binding AND b.owner_user_id=@owner AND v.kind='agent_speech'
            ) replies
            """, ownerDb.Connection);
        pauses.Parameters.AddWithValue("binding", bindingId);
        pauses.Parameters.AddWithValue("owner", identity.User.Id);
        long spokenInParts = 0, withAudiblePause = 0;
        await using (var counts = await pauses.ExecuteReaderAsync(cancellationToken))
            if (await counts.ReadAsync(cancellationToken)) (spokenInParts, withAudiblePause) = (counts.GetInt64(0), counts.GetInt64(1));
        return Results.Ok(new
        {
            activity,
            limit = MaximumVoiceActivity,
            retentionDays = ChannelVoiceActivityLog.RetentionDays,
            pauses = new { spokenInParts, withAudiblePause, audibleMs = ChannelVoiceOutboxWorker.AudiblePauseMs }
        });
    }

    // The caller's own failed work on this connection that has not been dismissed, newest first: messages that could
    // not be processed, and replies that were refused, failed, or whose delivery is unknown. No message text.
    private static async Task<IResult> ReadFailuresAsync(Guid accountId, HttpContext httpContext, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        await using var ownerDb = await OwnerDb.ScopeAsync(ConnectionString(configuration), identity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT * FROM (
                SELECT i.id, 'inbound' AS direction, i.status, i.disposition AS reason, i.error AS detail, i.updated_at,
                       b.display_name
                FROM channel_inbound_events i
                LEFT JOIN channel_bindings b ON b.id=i.binding_id AND b.owner_user_id=i.owner_user_id
                WHERE i.owner_user_id=@owner AND i.account_id=@account AND i.status='failed'
                  AND (i.failure_dismissed_at IS NULL OR i.failure_dismissed_at < i.updated_at)
                UNION ALL
                SELECT o.id, 'outbound', o.status, NULL, o.last_error, o.updated_at, b.display_name
                FROM channel_outbox o
                LEFT JOIN channel_bindings b ON b.id=o.binding_id AND b.owner_user_id=o.owner_user_id
                WHERE o.owner_user_id=@owner AND o.account_id=@account
                  AND o.status IN ('rejected','failed','indeterminate') AND (o.failure_dismissed_at IS NULL OR o.failure_dismissed_at < o.updated_at)
            ) failures
            ORDER BY updated_at DESC, id
            LIMIT {MaximumFailures};
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        command.Parameters.AddWithValue("account", accountId);
        var failures = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            failures.Add(new
            {
                id = reader.GetGuid(0),
                direction = reader.GetString(1),
                status = reader.GetString(2),
                reason = reader.IsDBNull(3) ? null : reader.GetString(3),
                detail = reader.IsDBNull(4) ? null : reader.GetString(4),
                at = reader.GetDateTime(5),
                bindingName = reader.IsDBNull(6) ? null : reader.GetString(6)
            });
        await reader.DisposeAsync();
        var total = await CountAsync(ownerDb.Connection, null, identity.User.Id, accountId, cancellationToken);
        return Results.Ok(new { failures, limit = MaximumFailures, total });
    }

    internal sealed record DismissFailuresRequest(IReadOnlyList<Guid>? Ids);

    // Takes exactly the listed failures (the ids the caller was shown) out of the counts and the list, and answers how
    // many remain. Nothing is retried or deleted: the rows keep their status and error, and one that fails again later
    // (its row changes after the dismissal) counts again.
    private static async Task<IResult> DismissFailuresAsync(Guid accountId, DismissFailuresRequest request, IConfiguration configuration,
        CurrentIdentity identity, CancellationToken cancellationToken)
    {
        if (request.Ids is not { Count: > 0 and <= MaximumFailures } ids || ids.Distinct().Count() != ids.Count)
            return Results.BadRequest(new { error = $"Name 1 to {MaximumFailures} distinct failures to dismiss." });
        await using var ownerDb = await OwnerDb.BeginAsync(ConnectionString(configuration), identity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand("""
            WITH inbound AS (
                UPDATE channel_inbound_events i SET failure_dismissed_at=clock_timestamp()
                WHERE i.owner_user_id=@owner AND i.account_id=@account AND i.status='failed' AND i.id = ANY(@ids)
                  AND (i.failure_dismissed_at IS NULL OR i.failure_dismissed_at < i.updated_at)
                RETURNING 1
            ), outbound AS (
                UPDATE channel_outbox o SET failure_dismissed_at=clock_timestamp()
                WHERE o.owner_user_id=@owner AND o.account_id=@account
                  AND o.status IN ('rejected','failed','indeterminate') AND o.id = ANY(@ids)
                  AND (o.failure_dismissed_at IS NULL OR o.failure_dismissed_at < o.updated_at)
                RETURNING 1
            )
            SELECT (SELECT count(*) FROM inbound) + (SELECT count(*) FROM outbound);
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        var dismissed = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        var remaining = await CountAsync(ownerDb.Connection, ownerDb.Transaction, identity.User.Id, accountId, cancellationToken);
        await ownerDb.Transaction.CommitAsync(cancellationToken);
        return Results.Ok(new { dismissed, remaining });
    }

    // The caller's failures on this connection that are not dismissed (or failed again since).
    private static async Task<long> CountAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid account,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM channel_inbound_events i
                    WHERE i.owner_user_id=@owner AND i.account_id=@account AND i.status='failed'
                      AND (i.failure_dismissed_at IS NULL OR i.failure_dismissed_at < i.updated_at))
                 + (SELECT count(*) FROM channel_outbox o
                    WHERE o.owner_user_id=@owner AND o.account_id=@account AND o.status IN ('rejected','failed','indeterminate')
                      AND (o.failure_dismissed_at IS NULL OR o.failure_dismissed_at < o.updated_at));
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("account", account);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}
