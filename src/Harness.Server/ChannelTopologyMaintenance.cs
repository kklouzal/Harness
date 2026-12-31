using Npgsql;
using NpgsqlTypes;

internal sealed class ChannelTopologyWakeSignal : CoalescingWakeSignal;

internal sealed record ChannelTopologyEvent(
    string EventKey,
    string Kind,
    string? NativeScopeId,
    string? NativeConversationId,
    string? NativeSubconversationId,
    string? NativeGroupId,
    DateTime? OccurredAt);

internal sealed record ChannelTopologyWorkItem(
    Guid Id,
    Guid AccountId,
    ChannelTopologyEvent Event,
    int AttemptCount);

internal static class ChannelTopologyContract
{
    internal static ChannelTopologyEvent Validate(ChannelTopologyEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var eventKey = ChannelManagementValidation.ValidateRequiredText(
            value.EventKey, "Channel topology event key", 500);
        if (value.Kind is not (
                "scope_available" or "scope_changed" or "scope_unavailable"
                or "conversation_available" or "conversation_changed"
                or "conversation_unavailable" or "subconversation_available"
                or "subconversation_changed" or "subconversation_unavailable"
                or "group_changed"))
            throw new ChannelProtocolException(
                "Channel adapter returned an unknown topology event kind.");
        var scope = ChannelManagementValidation.ValidateOptionalText(
            value.NativeScopeId, "Native topology scope ID", 500);
        var conversation = ChannelManagementValidation.ValidateOptionalText(
            value.NativeConversationId, "Native topology conversation ID", 500);
        var sub = ChannelManagementValidation.ValidateOptionalText(
            value.NativeSubconversationId,
            "Native topology sub-conversation ID", 500);
        var group = ChannelManagementValidation.ValidateOptionalText(
            value.NativeGroupId, "Native topology group ID", 500);
        var isScope = value.Kind.StartsWith("scope_", StringComparison.Ordinal);
        var isConversation = value.Kind.StartsWith(
            "conversation_", StringComparison.Ordinal);
        var isSubconversation = value.Kind.StartsWith(
            "subconversation_", StringComparison.Ordinal);
        if (scope is null
            || isScope && (conversation is not null || sub is not null || group is not null)
            || isConversation && (conversation is null || sub is not null || group is not null)
            || isSubconversation && (conversation is null || sub is null || group is not null)
            || value.Kind == "group_changed"
                && (conversation is not null || sub is not null || group is null))
            throw new ChannelProtocolException(
                "Channel adapter returned inconsistent topology metadata.");
        if (value.OccurredAt?.Kind == DateTimeKind.Unspecified)
            throw new ChannelProtocolException(
                "Channel adapter returned an ambiguous topology timestamp.");
        return value with
        {
            EventKey = eventKey,
            NativeScopeId = scope,
            NativeConversationId = conversation,
            NativeSubconversationId = sub,
            NativeGroupId = group,
            OccurredAt = value.OccurredAt?.ToUniversalTime()
        };
    }
}

internal sealed class ChannelTopologyStore(
    IConfiguration configuration,
    ChannelTopologyWakeSignal wakeSignal)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    internal async Task ReceiveAsync(
        ChannelAccountContext account,
        ChannelTopologyEvent value,
        CancellationToken cancellationToken)
    {
        value = ChannelTopologyContract.Validate(value);
        // Persist a single observation instant even when an adapter omitted one.
        // A retry must not become newer merely because it was retried later.
        value = value with { OccurredAt = value.OccurredAt ?? DateTime.UtcNow };
        const string sql = """
            INSERT INTO channel_topology_events
                (id, account_id, event_key, kind,
                 native_scope_id, native_conversation_id,
                 native_subconversation_id, native_group_id, occurred_at)
            VALUES (gen_random_uuid(), @account, @key, @kind,
                    @scope, @conversation, @subconversation, @group, @occurred)
            ON CONFLICT (account_id, event_key) DO NOTHING;
            """;
        int inserted;
        await using (var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken))
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("account", account.Id);
            command.Parameters.AddWithValue("key", value.EventKey);
            command.Parameters.AddWithValue("kind", value.Kind);
            AddText(command, "scope", value.NativeScopeId);
            AddText(command, "conversation", value.NativeConversationId);
            AddText(command, "subconversation", value.NativeSubconversationId);
            AddText(command, "group", value.NativeGroupId);
            command.Parameters.Add("occurred", NpgsqlDbType.TimestampTz).Value =
                (object?)value.OccurredAt ?? DBNull.Value;
            inserted = await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (inserted == 1) wakeSignal.Signal();
    }

    internal async Task<ChannelTopologyWorkItem?> ClaimAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            WITH candidate AS (
                SELECT id FROM channel_topology_events
                WHERE available_at <= clock_timestamp()
                  AND (status='received'
                       OR status='processing' AND lease_until < clock_timestamp())
                ORDER BY available_at, created_at, id
                FOR UPDATE SKIP LOCKED LIMIT 1
            )
            UPDATE channel_topology_events event
            SET status='processing', attempt_count=attempt_count+1,
                lease_until=clock_timestamp()+interval '1 minute',
                updated_at=clock_timestamp()
            FROM candidate WHERE event.id=candidate.id
            RETURNING event.id, event.account_id,
                      event.event_key, event.kind, event.native_scope_id,
                      event.native_conversation_id,
                      event.native_subconversation_id, event.native_group_id,
                      event.occurred_at, event.attempt_count;
            """;
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetGuid(0), reader.GetGuid(1),
            new(reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetDateTime(8)),
            reader.GetInt32(9));
    }

    // One event reaches the bindings of each owner with a route on the connection, one owner's transaction at a
    // time. Facts apply only when newer, so a retry after a partial pass changes nothing it already applied.
    internal async Task ApplyAsync(
        ChannelTopologyWorkItem item,
        CancellationToken cancellationToken)
    {
        var observation = ChannelTopologyContract.Validate(item.Event);
        foreach (var owner in await ChannelOwners.OfConnectionAsync(_connectionString, item.AccountId, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
            await ChannelNativeAvailability.ApplyTopologyAsync(ownerDb.Connection, ownerDb.Transaction,
                owner, item.AccountId, observation, cancellationToken);
            await ownerDb.CommitAsync(cancellationToken);
        }
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var finish = new NpgsqlCommand("""
            UPDATE channel_topology_events
            SET status='applied', lease_until=NULL, error=NULL,
                updated_at=clock_timestamp()
            WHERE id=@id AND status='processing' AND attempt_count=@attempt;
            """, connection);
        finish.Parameters.AddWithValue("id", item.Id);
        finish.Parameters.AddWithValue("attempt", item.AttemptCount);
        await finish.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task FailOrRequeueAsync(
        ChannelTopologyWorkItem item,
        string error,
        CancellationToken cancellationToken)
    {
        var retry = item.AttemptCount < 8;
        const string sql = """
            UPDATE channel_topology_events
            SET status=@status, available_at=clock_timestamp()+@delay,
                lease_until=NULL, error=@error, updated_at=clock_timestamp()
            WHERE id=@id AND status='processing' AND attempt_count=@attempt;
            """;
        await using (var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken))
        {
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", item.Id);
            command.Parameters.AddWithValue("attempt", item.AttemptCount);
            command.Parameters.AddWithValue("status", retry ? "received" : "failed");
            command.Parameters.AddWithValue("delay",
                retry ? TimeSpan.FromSeconds(Math.Min(60, 1 << item.AttemptCount))
                      : TimeSpan.Zero);
            command.Parameters.AddWithValue("error", ChannelInboxStore.Bound(error, 1_000));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        if (retry) wakeSignal.Signal();
    }

    private static void AddText(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(name, NpgsqlDbType.Text).Value =
            (object?)value ?? DBNull.Value;
}

internal sealed class ChannelTopologyWorker(
    ChannelTopologyStore store,
    ChannelTopologyWakeSignal wakeSignal,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelTopologyWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ChannelTopologyWorkItem? item;
                try { item = await store.ClaimAsync(stoppingToken); }
                catch (Exception exception) when (
                    exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception,
                            "Channel topology maintenance claim failed; retrying");
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }
                if (item is null)
                {
                    await wakeSignal.WaitAsync(wakeSignal.Idle(TimeSpan.FromSeconds(2)), stoppingToken);
                    continue;
                }
                try { await store.ApplyAsync(item, stoppingToken); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception,
                            "Channel topology event {TopologyEventId} failed", item.Id);
                    try { await store.FailOrRequeueAsync(item, exception.Message, stoppingToken); }
                    catch (Exception persistence) when (persistence is NpgsqlException or TimeoutException)
                    {
                        // The lease recovers the event. Escaping here would end the worker, and with it the server.
                        if (logger.IsEnabled(LogLevel.Warning))
                            logger.LogWarning(persistence,
                                "Channel topology event {TopologyEventId} could not be requeued; its lease will recover it", item.Id);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
