using Npgsql;
using NpgsqlTypes;

/// <summary>Publishes read-only invalidations after a receipt or its context has committed.</summary>
internal sealed class ChannelChatterNotifier(
    IConfiguration configuration, UserNotificationBroadcaster notifications, ILogger<ChannelChatterNotifier> logger)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal Task AnnounceAsync(Guid ownerUserId, Guid eventId, CancellationToken cancellationToken) =>
        AnnounceAsync(ownerUserId, [eventId], cancellationToken);

    internal Task AnnounceAsync(Guid ownerUserId, Guid[] eventIds, CancellationToken cancellationToken) =>
        AnnounceAsync(ownerUserId, eventIds, null, includePending: false, cancellationToken);

    // An edit can return a formerly visible message to the inbox. Invalidate its old page immediately.
    internal Task AnnounceMutationAsync(Guid ownerUserId, Guid[] eventIds, Guid? previousConversationId, CancellationToken cancellationToken) =>
        AnnounceAsync(ownerUserId, eventIds, previousConversationId, includePending: true, cancellationToken);

    private async Task AnnounceAsync(Guid ownerUserId, Guid[] eventIds, Guid? previousConversationId, bool includePending,
        CancellationToken cancellationToken)
    {
        if (eventIds.Length == 0) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ChannelReplyAdmission.DefaultTimeout);
        try
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, deadline.Token);
            await using var command = new NpgsqlCommand($"""
                WITH changed AS (
                    SELECT unnest(@events) AS id
                    UNION
                    SELECT context.id FROM channel_inbound_events context
                    WHERE context.owner_user_id=@owner AND context.context_event_id=ANY(@events)
                )
                SELECT e.id, {ChannelChatterEndpoints.RoutedConversationSql} AS conversation_id
                FROM changed
                JOIN channel_inbound_events e ON e.id=changed.id AND e.owner_user_id=@owner
                {ChannelChatterEndpoints.RouteJoinsSql}
                WHERE e.kind='message' AND e.conversation_kind='group'
                    AND ((@include_pending AND e.id=ANY(@events)) OR {ChannelChatterEndpoints.SettledSql})
                UNION
                SELECT @source, @previous_conversation WHERE @previous_conversation::uuid IS NOT NULL;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("events", eventIds);
            command.Parameters.AddWithValue("include_pending", includePending);
            command.Parameters.AddWithValue("source", eventIds[0]);
            command.Parameters.Add("previous_conversation", NpgsqlDbType.Uuid).Value = (object?)previousConversationId ?? DBNull.Value;
            await using var reader = await command.ExecuteReaderAsync(deadline.Token);
            while (await reader.ReadAsync(deadline.Token))
                if (!reader.IsDBNull(1))
                    notifications.NotifyChannelChatter(ownerUserId, reader.GetGuid(1), reader.GetGuid(0));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException
            || exception is OperationCanceledException && deadline.IsCancellationRequested)
        {
            // The receipt has committed. Reconnects read the rows even if the notification could not be sent.
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception, "Chatter invalidation could not be read for owner {OwnerUserId}", ownerUserId);
        }
    }
}
