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
    Guid OwnerUserId,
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
                (id, owner_user_id, account_id, event_key, kind,
                 native_scope_id, native_conversation_id,
                 native_subconversation_id, native_group_id, occurred_at)
            VALUES (gen_random_uuid(), @owner, @account, @key, @kind,
                    @scope, @conversation, @subconversation, @group, @occurred)
            ON CONFLICT (owner_user_id, account_id, event_key) DO NOTHING;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", account.OwnerUserId);
        command.Parameters.AddWithValue("account", account.Id);
        command.Parameters.AddWithValue("key", value.EventKey);
        command.Parameters.AddWithValue("kind", value.Kind);
        AddText(command, "scope", value.NativeScopeId);
        AddText(command, "conversation", value.NativeConversationId);
        AddText(command, "subconversation", value.NativeSubconversationId);
        AddText(command, "group", value.NativeGroupId);
        command.Parameters.Add("occurred", NpgsqlDbType.TimestampTz).Value =
            (object?)value.OccurredAt ?? DBNull.Value;
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 1)
            wakeSignal.Signal();
    }

    internal async Task<ChannelTopologyWorkItem?> ClaimAsync(
        CancellationToken cancellationToken)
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
            RETURNING event.id, event.owner_user_id, event.account_id,
                      event.event_key, event.kind, event.native_scope_id,
                      event.native_conversation_id,
                      event.native_subconversation_id, event.native_group_id,
                      event.occurred_at, event.attempt_count;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            new(reader.GetString(3), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetDateTime(9)),
            reader.GetInt32(10));
    }

    internal async Task ApplyAsync(
        ChannelTopologyWorkItem item,
        CancellationToken cancellationToken)
    {
        var available = !item.Event.Kind.EndsWith(
            "_unavailable", StringComparison.Ordinal);
        var reason = available ? null : item.Event.Kind;
        var observedAt = item.Event.OccurredAt
            ?? throw new ChannelProtocolException(
                "Stored channel topology event has no observation timestamp.");
        var sql = item.Event.Kind switch
        {
            "scope_available" or "scope_changed" or "scope_unavailable" => """
                UPDATE channel_bindings
                SET native_available=CASE
                        WHEN @available
                             AND native_availability_reason='scope_unavailable'
                          THEN TRUE
                        WHEN NOT @available THEN FALSE
                        ELSE native_available
                    END,
                    native_availability_reason=CASE
                        WHEN @available
                             AND native_availability_reason='scope_unavailable'
                          THEN NULL
                        WHEN NOT @available AND native_available THEN @reason
                        ELSE native_availability_reason
                    END,
                    native_observed_at=@observed, updated_at=clock_timestamp()
                WHERE owner_user_id=@owner AND account_id=@account
                  AND native_scope_id=@scope
                  AND (NOT @available
                       OR native_availability_reason='scope_unavailable')
                  AND (native_observed_at IS NULL OR native_observed_at < @observed);
                """,
            "conversation_available" or "conversation_changed"
                or "conversation_unavailable" => """
                UPDATE channel_bindings
                SET native_available=CASE
                        WHEN @available
                             AND native_availability_reason='conversation_unavailable'
                          THEN TRUE
                        WHEN NOT @available THEN FALSE
                        ELSE native_available
                    END,
                    native_availability_reason=CASE
                        WHEN @available
                             AND native_availability_reason='conversation_unavailable'
                          THEN NULL
                        WHEN NOT @available
                             AND native_availability_reason IS DISTINCT FROM
                                 'subconversation_unavailable'
                          THEN @reason
                        ELSE native_availability_reason
                    END,
                    native_observed_at=@observed, updated_at=clock_timestamp()
                WHERE owner_user_id=@owner AND account_id=@account
                  AND native_scope_id=@scope
                  AND native_conversation_id=@conversation
                  AND (NOT @available
                       OR native_availability_reason='conversation_unavailable')
                  AND (native_observed_at IS NULL OR native_observed_at < @observed);
                """,
            "subconversation_available" or "subconversation_changed"
                or "subconversation_unavailable" => """
                WITH updated_children AS (
                    UPDATE channel_binding_subconversations child
                    SET native_available=@available,
                        native_availability_reason=@reason,
                        native_observed_at=@observed, updated_at=clock_timestamp()
                    FROM channel_bindings binding
                    WHERE child.binding_id=binding.id
                      AND child.owner_user_id=binding.owner_user_id
                      AND child.owner_user_id=@owner
                      AND binding.account_id=@account
                      AND binding.native_scope_id=@scope
                      AND binding.native_conversation_id=@conversation
                      AND child.native_subconversation_id=@subconversation
                      AND (NOT @available OR child.native_availability_reason=
                           'subconversation_unavailable')
                      AND (child.native_observed_at IS NULL
                           OR child.native_observed_at < @observed)
                    RETURNING child.id
                )
                UPDATE channel_bindings
                SET native_available=CASE
                        WHEN @available
                             AND native_availability_reason='subconversation_unavailable'
                          THEN TRUE
                        WHEN NOT @available THEN FALSE
                        ELSE native_available
                    END,
                    native_availability_reason=CASE
                        WHEN @available
                             AND native_availability_reason='subconversation_unavailable'
                          THEN NULL
                        WHEN NOT @available THEN @reason
                        ELSE native_availability_reason
                    END,
                    native_observed_at=@observed, updated_at=clock_timestamp()
                WHERE owner_user_id=@owner AND account_id=@account
                  AND native_scope_id=@scope
                  AND native_conversation_id=@conversation
                  AND native_thread_id=@subconversation
                  AND routing_mode='single'
                  AND (NOT @available OR native_availability_reason=
                       'subconversation_unavailable')
                  AND (native_observed_at IS NULL OR native_observed_at < @observed);
                """,
            "group_changed" => "SELECT 1;",
            _ => throw new ChannelProtocolException(
                "Stored channel topology event has an unknown kind.")
        };
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("available", available);
            AddText(command, "reason", reason);
            command.Parameters.AddWithValue("observed", observedAt);
            command.Parameters.AddWithValue("owner", item.OwnerUserId);
            command.Parameters.AddWithValue("account", item.AccountId);
            AddText(command, "scope", item.Event.NativeScopeId);
            AddText(command, "conversation", item.Event.NativeConversationId);
            AddText(command, "subconversation", item.Event.NativeSubconversationId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var finish = new NpgsqlCommand("""
            UPDATE channel_topology_events
            SET status='applied', lease_until=NULL, error=NULL,
                updated_at=clock_timestamp()
            WHERE id=@id AND status='processing';
            """, connection, transaction))
        {
            finish.Parameters.AddWithValue("id", item.Id);
            await finish.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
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
            WHERE id=@id AND status='processing';
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", item.Id);
        command.Parameters.AddWithValue("status", retry ? "received" : "failed");
        command.Parameters.AddWithValue("delay",
            retry ? TimeSpan.FromSeconds(Math.Min(60, 1 << item.AttemptCount))
                  : TimeSpan.Zero);
        command.Parameters.AddWithValue("error", ChannelInboxStore.Bound(error, 1_000));
        await command.ExecuteNonQueryAsync(cancellationToken);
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
                    logger.LogWarning(exception,
                        "Channel topology maintenance claim failed; retrying");
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }
                if (item is null)
                {
                    await wakeSignal.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }
                try { await store.ApplyAsync(item, stoppingToken); }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception,
                        "Channel topology event {TopologyEventId} failed", item.Id);
                    await store.FailOrRequeueAsync(
                        item, exception.Message, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
