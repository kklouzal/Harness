using Npgsql;
using NpgsqlTypes;

/// <summary>A row of the routing projection: where one exact native address goes, and nothing else.</summary>
internal sealed record ChannelRoute(Guid BindingId, Guid OwnerUserId, long Generation, DateTime GenerationStartedAt, bool Enabled);

/// <summary>What a stored event's private row carries, copied from its global receipt.</summary>
internal sealed record ChannelLineage(Guid BindingId, Guid OwnerUserId, long RouteGeneration, long ConnectionGeneration);

internal static class ChannelEventRetention
{
    // How far back any adapter may redeliver an event: the bridge replays only its live stream and recent thread
    // history, in minutes. An older event could be one whose receipt is gone, so it is refused instead of being
    // taken as new. Receipts outlive it by a margin; retention never reaches it.
    internal static readonly TimeSpan AdapterReplayHorizon = TimeSpan.FromDays(7);
    internal static readonly TimeSpan RejectedReceiptRetention = TimeSpan.FromDays(30);
}

/// <summary>
/// Binding-first routing (spec 10.2): validate against the connection, resolve the unique route, require an
/// enabled route and an active Administrator owner, authorize the participant and operation, persist the
/// receipt with its private row, and only then read privately under that owner. A rejected event leaves only
/// its compact receipt: no owner is established for its content, so its content is not stored, and a later
/// binding of the address can never turn it into work.
/// </summary>
internal static class ChannelRouteAdmission
{
    internal sealed record Request(
        ChannelAccountContext Account, string EventKey, string ConversationKind, ChannelNativeAddress Address,
        string NativeUserId, string NativeMessageId, string ChannelMode, DateTime? OccurredAt);

    internal const string Stream = "inbound";

    /// <summary>
    /// Runs the six steps. <paramref name="persist"/> writes the private row with the event ID in the receipt's
    /// transaction: admitted, or (false) a participant the route's owner did not authorize, which keeps only who
    /// spoke there, never what they said. Returns the lineage of a newly admitted event, or null otherwise.
    /// </summary>
    internal static async Task<ChannelLineage?> AdmitAsync(
        string connectionString, Request request,
        Func<NpgsqlConnection, NpgsqlTransaction, Guid, ChannelLineage, bool, Task> persist,
        CancellationToken cancellationToken)
    {
        // Everything an owner-free read can decide, in one statement, on a connection closed before the owner's
        // transaction opens: an event holds one pool connection at a time. The owner's transaction then decides
        // again, under locks, only what can have changed since: the owner, the connection and the binding.
        Prepared prepared;
        await using (var system = await SystemDb.OpenAsync(connectionString, cancellationToken))
        {
            prepared = await PrepareAsync(system, request, cancellationToken);
            if (prepared.Seen) return null;
            var early = prepared.ConnectionGeneration is null ? "connection_fenced"
                : prepared.Route is not { } candidate ? "no_route"
                : !candidate.Enabled ? "route_disabled"
                : !prepared.OwnerEligible ? "owner_ineligible"
                : prepared.SuspensionPending ? "connection_fenced"
                : ProvenanceRefusal(candidate, request.OccurredAt, DateTime.UtcNow);
            if (early is not null)
            {
                await RejectAsync(system, null, request.Account.Id, Stream, request.EventKey, request.NativeMessageId, early,
                    prepared.ConnectionGeneration is null ? null : prepared.Route,
                    prepared.ConnectionGeneration, cancellationToken);
                return null;
            }
        }
        var route = prepared.Route!;
        var connectionGeneration = prepared.ConnectionGeneration!.Value;

        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, route.OwnerUserId, cancellationToken);
        var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
        // Owner, connection, binding: the order management takes, so a binding closing or a connection being
        // fenced either sees this admission and settles it, or this admission sees the change. The route's
        // enabled state and provenance cannot change while its generation holds.
        var refusal = !await LockEligibleOwnerAsync(connection, transaction, route.OwnerUserId, cancellationToken) ? "owner_ineligible"
            : await LockConnectionAsync(connection, transaction, request.Account, route.OwnerUserId, cancellationToken) != connectionGeneration
                ? "connection_fenced"
            : !await LockCurrentBindingAsync(connection, transaction, route, cancellationToken) ? "route_changed"
            : await AuthorizationRefusalAsync(connection, transaction, route, request, cancellationToken);
        if (refusal is not null and not "not_authorized")
        {
            await RejectAsync(connection, transaction, request.Account.Id, Stream, request.EventKey, request.NativeMessageId,
                refusal, route, connectionGeneration, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        }
        var id = Guid.NewGuid();
        var lineage = new ChannelLineage(route.BindingId, route.OwnerUserId, route.Generation, connectionGeneration);
        if (!await InsertReceiptAsync(connection, transaction, id, request.Account.Id, Stream, request.EventKey,
                request.NativeMessageId, refusal ?? "admitted", route, connectionGeneration, cancellationToken))
            return null;
        await persist(connection, transaction, id, lineage, refusal is null);
        await transaction.CommitAsync(cancellationToken);
        return refusal is null ? lineage : null;
    }

    // The exact address, else a parent that may route this thread to a child (route columns of channel_routes).
    private const string RouteMatchSql = """
        account_id=@account AND native_conversation_id=@conversation
          AND native_scope_id IS NOT DISTINCT FROM @scope
          AND (native_thread_id IS NOT DISTINCT FROM @thread OR (@thread IS NOT NULL AND native_thread_id IS NULL))
        ORDER BY native_thread_id NULLS LAST
        LIMIT 1
        """;

    // A suspension of this owner's bindings that the connection's identity change queued and no worker has applied
    // yet already fences the route (spec 10.3; harness_channel_lineage_current refuses it the same way).
    private const string SuspensionPendingSql = """
        EXISTS (SELECT 1 FROM channel_connection_maintenance pending
            WHERE pending.account_id=@account AND pending.owner_user_id=@owner AND pending.suspend_reason IS NOT NULL)
        """;

    private sealed record Prepared(bool Seen, long? ConnectionGeneration, ChannelRoute? Route, bool OwnerEligible, bool SuspensionPending);

    // Steps 1-3 without an owner: the receipt, the connection's usable generation, the route, its owner's role and
    // state, a pending suspension. Reads no private row.
    private static async Task<Prepared> PrepareAsync(NpgsqlConnection connection, Request request, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM channel_event_receipts
                       WHERE account_id=@account AND stream=@stream AND event_key=@key),
                   account.connection_generation,
                   route.binding_id, route.owner_user_id, route.generation, route.generation_started_at, route.enabled,
                   COALESCE(owner_account.state='active' AND owner_account.role='Administrator', FALSE),
                   {SuspensionPendingSql.Replace("@owner", "route.owner_user_id", StringComparison.Ordinal)}
            FROM (SELECT 1) AS event
            LEFT JOIN channel_accounts account ON account.id=@account AND account.enabled AND account.retired_at IS NULL
              AND account.authentication_state IN ('not_required','authenticated')
            LEFT JOIN LATERAL (SELECT binding_id, owner_user_id, generation, generation_started_at, enabled
                FROM channel_routes WHERE {RouteMatchSql}) route ON TRUE
            LEFT JOIN users owner_account ON owner_account.id=route.owner_user_id;
            """, connection);
        command.Parameters.AddWithValue("account", request.Account.Id);
        command.Parameters.AddWithValue("stream", Stream);
        command.Parameters.AddWithValue("key", request.EventKey);
        command.Parameters.AddWithValue("conversation", request.Address.ConversationId);
        command.Parameters.Add("scope", NpgsqlDbType.Text).Value = (object?)request.Address.ScopeId ?? DBNull.Value;
        command.Parameters.Add("thread", NpgsqlDbType.Text).Value = (object?)request.Address.ThreadId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new(reader.GetBoolean(0),
            Usable(request.Account, reader.IsDBNull(1) ? null : reader.GetInt64(1)),
            reader.IsDBNull(2) ? null
                : new(reader.GetGuid(2), reader.GetGuid(3), reader.GetInt64(4), reader.GetDateTime(5), reader.GetBoolean(6)),
            reader.GetBoolean(7), reader.GetBoolean(8));
    }

    // Holds the owner's role and state for the transaction, and reads them.
    private static async Task<bool> LockEligibleOwnerAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT state='active' AND role='Administrator' FROM users WHERE id=@owner FOR SHARE", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    // Holds the connection's generation for the transaction; null when it can no longer accept this caller's input,
    // or when a suspension of this owner's bindings on it is pending.
    private static async Task<long?> LockConnectionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ChannelAccountContext account, Guid owner,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT connection_generation, {SuspensionPendingSql} FROM channel_accounts
            WHERE id=@account AND enabled AND retired_at IS NULL
              AND authentication_state IN ('not_required','authenticated')
            FOR SHARE;
            """, connection, transaction);
        command.Parameters.AddWithValue("account", account.Id);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && !reader.GetBoolean(1) ? Usable(account, reader.GetInt64(0)) : null;
    }

    /// <summary>The address's route: the exact one, else a parent that may route this thread to a child.</summary>
    internal static async Task<ChannelRoute?> ResolveAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid account, ChannelNativeAddress address,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT binding_id, owner_user_id, generation, generation_started_at, enabled
            FROM channel_routes
            WHERE {RouteMatchSql};
            """, connection, transaction);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("conversation", address.ConversationId);
        command.Parameters.Add("scope", NpgsqlDbType.Text).Value = (object?)address.ScopeId ?? DBNull.Value;
        command.Parameters.Add("thread", NpgsqlDbType.Text).Value = (object?)address.ThreadId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetDateTime(3), reader.GetBoolean(4))
            : null;
    }

    // The projection changes only with its binding, in that binding's transaction, so holding the binding row
    // holds the route: it is still the generation that was resolved, or it has changed.
    private static async Task<bool> LockCurrentBindingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ChannelRoute route, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT route_generation FROM channel_bindings WHERE id=@binding AND owner_user_id=@owner FOR SHARE",
            connection, transaction);
        command.Parameters.AddWithValue("binding", route.BindingId);
        command.Parameters.AddWithValue("owner", route.OwnerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as long? == route.Generation;
    }

    /// <summary>The binding holding exactly this address, whoever owns it; nothing else about it.</summary>
    internal static async Task<Guid?> ReadExactOccupantAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid account, ChannelNativeAddress address, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT binding_id FROM channel_routes
            WHERE account_id=@account AND native_conversation_id=@conversation
              AND native_scope_id IS NOT DISTINCT FROM @scope AND native_thread_id IS NOT DISTINCT FROM @thread;
            """, connection, transaction);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("conversation", address.ConversationId);
        command.Parameters.Add("scope", NpgsqlDbType.Text).Value = (object?)address.ScopeId ?? DBNull.Value;
        command.Parameters.Add("thread", NpgsqlDbType.Text).Value = (object?)address.ThreadId ?? DBNull.Value;
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    // The connection's generation, when it can still accept input from this caller. A context read before the
    // connection's last fence is a stale callback: it never reaches a route.
    internal static async Task<long?> ReadUsableGenerationAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, ChannelAccountContext account,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT connection_generation FROM channel_accounts
            WHERE id=@account AND enabled AND retired_at IS NULL
              AND authentication_state IN ('not_required','authenticated');
            """, connection, transaction);
        command.Parameters.AddWithValue("account", account.Id);
        return Usable(account, await command.ExecuteScalarAsync(cancellationToken) as long?);
    }

    private static long? Usable(ChannelAccountContext account, long? current) =>
        current is { } generation && account.ConnectionGeneration is { } captured && captured != generation ? null : current;

    /// <summary>
    /// Why an event's age cannot establish this route generation: it predates the generation, or is older than
    /// the replay horizon (its receipt may be gone), or has no timestamp while a replay could still predate the
    /// generation. A native clock slightly behind this one refuses a message sent in the first moments of a
    /// generation; that is the safe direction.
    /// </summary>
    internal static string? ProvenanceRefusal(ChannelRoute route, DateTime? occurredAt, DateTime now)
    {
        if (occurredAt is { } at)
            return at < route.GenerationStartedAt || now - at > ChannelEventRetention.AdapterReplayHorizon ? "provenance_too_old" : null;
        return now - route.GenerationStartedAt < ChannelEventRetention.AdapterReplayHorizon ? "provenance_ambiguous" : null;
    }

    // Step 4: the binding's exact shape and native allowlist, read under the route's owner.
    private static async Task<string?> AuthorizationRefusalAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, ChannelRoute route, Request request,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT 1
            FROM channel_bindings b
            JOIN channel_allowed_users u ON u.binding_id=b.id AND u.owner_user_id=b.owner_user_id
            WHERE b.id=@binding AND b.owner_user_id=@owner AND b.enabled
              AND b.channel_mode=@mode AND b.conversation_kind=@kind
              AND u.native_user_id=@user AND u.enabled
              AND (b.native_thread_id IS NOT DISTINCT FROM @thread
                   OR (b.routing_mode='subconversation' AND b.native_thread_id IS NULL AND @thread IS NOT NULL));
            """, connection, transaction);
        command.Parameters.AddWithValue("binding", route.BindingId);
        command.Parameters.AddWithValue("owner", route.OwnerUserId);
        command.Parameters.AddWithValue("mode", request.ChannelMode);
        command.Parameters.AddWithValue("kind", request.ConversationKind);
        command.Parameters.AddWithValue("user", request.NativeUserId);
        command.Parameters.Add("thread", NpgsqlDbType.Text).Value = (object?)request.Address.ThreadId ?? DBNull.Value;
        return await command.ExecuteScalarAsync(cancellationToken) is null ? "not_authorized" : null;
    }

    internal static async Task<bool> ReceiptExistsAsync(
        NpgsqlConnection connection, Guid account, string stream, string eventKey, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT 1 FROM channel_event_receipts WHERE account_id=@account AND stream=@stream AND event_key=@key", connection);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("stream", stream);
        command.Parameters.AddWithValue("key", eventKey);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    internal static Task RejectAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid account, string stream, string eventKey,
        string? nativeMessageId, string disposition, ChannelRoute? route, long? connectionGeneration, CancellationToken cancellationToken) =>
        InsertReceiptAsync(connection, transaction, Guid.NewGuid(), account, stream, eventKey, nativeMessageId, disposition,
            route, connectionGeneration, cancellationToken);

    internal static async Task<bool> InsertReceiptAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid id, Guid account, string stream, string eventKey,
        string? nativeMessageId, string disposition, ChannelRoute? route, long? connectionGeneration, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_event_receipts (id, account_id, stream, event_key, disposition, native_message_id,
                owner_user_id, binding_id, route_generation, connection_generation)
            VALUES (@id, @account, @stream, @key, @disposition, @message, @owner, @binding, @generation, @connection_generation)
            ON CONFLICT (account_id, stream, event_key) DO NOTHING;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("stream", stream);
        command.Parameters.AddWithValue("key", eventKey);
        command.Parameters.AddWithValue("disposition", disposition);
        command.Parameters.Add("message", NpgsqlDbType.Text).Value = (object?)nativeMessageId ?? DBNull.Value;
        command.Parameters.Add("owner", NpgsqlDbType.Uuid).Value = (object?)route?.OwnerUserId ?? DBNull.Value;
        command.Parameters.Add("binding", NpgsqlDbType.Uuid).Value = (object?)route?.BindingId ?? DBNull.Value;
        command.Parameters.Add("generation", NpgsqlDbType.Bigint).Value = (object?)route?.Generation ?? DBNull.Value;
        command.Parameters.Add("connection_generation", NpgsqlDbType.Bigint).Value = (object?)connectionGeneration ?? DBNull.Value;
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>The owners of an edit's or deletion's original message, from its admitted receipts (at most two read).</summary>
    internal static async Task<IReadOnlyList<Guid>> ReadSourceOwnersAsync(
        NpgsqlConnection connection, Guid account, string nativeMessageId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT owner_user_id FROM channel_event_receipts
            WHERE account_id=@account AND native_message_id=@message AND stream='inbound' AND disposition='admitted'
            ORDER BY owner_user_id LIMIT 2;
            """, connection);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("message", nativeMessageId);
        var owners = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) owners.Add(reader.GetGuid(0));
        return owners;
    }
}

/// <summary>
/// Authority changes that reach channel work (spec 10.3, 9.4): an owner's demotion or disablement, a binding
/// closing, and a coordinated connection change. Each only ends a generation, which fences everything at once;
/// <see cref="SettleOwnerAsync"/> then settles that owner's unsent work under bounded owner transactions, and
/// is safe to repeat. Nothing here erases history or a receipt, and nothing is rerouted. Serialized with owner
/// purge through the owner row, as the channel stores' other writers are.
/// </summary>
internal sealed class ChannelRouteLifecycle(
    IConfiguration configuration,
    ChannelTransportWakeSignal outboxWake,
    ChannelInboxWakeSignal inboxWake,
    RunCancellationCoordinator? runCancellation = null,
    AssistantDeltaBroadcaster? broadcaster = null,
    RunWorkerWakeSignal? runWake = null)
{
    private const int BatchSize = 200;
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    /// <summary>A role change: demotion suspends and fences; promotion never replays or re-enables anything.</summary>
    internal async Task AfterRoleChangedAsync(Guid owner, string role, CancellationToken cancellationToken)
    {
        if (role != AccountRoles.Administrator) await SuspendOwnerAsync(owner, cancellationToken);
    }

    internal Task AfterDisabledAsync(Guid owner, CancellationToken cancellationToken) =>
        SuspendOwnerAsync(owner, cancellationToken);

    internal async Task SuspendOwnerAsync(Guid owner, CancellationToken cancellationToken)
    {
        await SuspendBindingsAsync(owner, null, "owner_ineligible", cancellationToken);
        await SettleOwnerAsync(owner, cancellationToken);
    }

    /// <summary>Closes the owner's enabled bindings, optionally of one connection. Only the owner re-enables them.</summary>
    internal async Task SuspendBindingsAsync(Guid owner, Guid? account, string reason, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        if (!await LockOwnerAsync(ownerDb, owner, cancellationToken)) return;
        await using var command = new NpgsqlCommand("""
            UPDATE channel_bindings
            SET enabled=FALSE, suspended_reason=@reason, revision=revision+1, updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND enabled AND (@account IS NULL OR account_id=@account);
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("reason", reason);
        command.Parameters.Add("account", NpgsqlDbType.Uuid).Value = (object?)account ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// Settles this owner's channel work whose lineage is no longer current, a batch per transaction until none
    /// remains. Unsent delivery is failed or skipped, an interrupted send becomes uncertain, active runs are
    /// cancelled, autonomous wakes are retired. Waiting input is the inbox worker's (it owns staged files).
    /// </summary>
    internal async Task<int> SettleOwnerAsync(Guid owner, CancellationToken cancellationToken)
    {
        var total = 0;
        while (true)
        {
            var settled = await SettleBatchAsync(owner, cancellationToken);
            total += settled;
            if (settled == 0) break;
        }
        if (total > 0)
        {
            outboxWake.Signal();
            inboxWake.Signal();
            runWake?.Signal();
        }
        return total;
    }

    private async Task<int> SettleBatchAsync(Guid owner, CancellationToken cancellationToken)
    {
        var cancelled = new List<RunCancellationMutation>();
        var settled = 0;
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken))
        {
            if (!await LockOwnerAsync(ownerDb, owner, cancellationToken)) return 0;
            await using (var delivery = new NpgsqlCommand(SettleDeliverySql, ownerDb.Connection, ownerDb.Transaction))
            {
                delivery.Parameters.AddWithValue("owner", owner);
                delivery.Parameters.AddWithValue("batch", BatchSize);
                settled += Convert.ToInt32(await delivery.ExecuteScalarAsync(cancellationToken));
            }
            var runs = new List<Guid>();
            await using (var active = new NpgsqlCommand("""
                SELECT r.id FROM runs r
                JOIN channel_inbound_events e ON e.id=r.channel_origin_event_id AND e.owner_user_id=r.owner_user_id
                WHERE r.owner_user_id=@owner AND r.status IN ('queued','running')
                  AND NOT harness_channel_lineage_current(e.binding_id, e.route_generation, e.connection_generation)
                ORDER BY r.created_at, r.id LIMIT @batch;
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                active.Parameters.AddWithValue("owner", owner);
                active.Parameters.AddWithValue("batch", BatchSize);
                await using var reader = await active.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) runs.Add(reader.GetGuid(0));
            }
            foreach (var run in runs)
                if (await RunCancellationPersistence.CancelInTransactionAsync(ownerDb.Connection, ownerDb.Transaction, owner, run,
                        cancellationToken, suppressAutonomousWakes: true) is { } mutation)
                {
                    cancelled.Add(mutation);
                    settled++;
                }
            await using (var wakes = new NpgsqlCommand(RetireWakesSql, ownerDb.Connection, ownerDb.Transaction))
            {
                wakes.Parameters.AddWithValue("owner", owner);
                wakes.Parameters.AddWithValue("batch", BatchSize);
                settled += await wakes.ExecuteNonQueryAsync(cancellationToken);
            }
            await ownerDb.CommitAsync(cancellationToken);
        }
        foreach (var mutation in cancelled)
        {
            if (mutation.StartedAt is not null) runCancellation?.Cancel(mutation.RunId);
            broadcaster?.NotifyDurableStateChanged(mutation.OwnerUserId, mutation.ConversationId);
        }
        return settled;
    }

    // Delivery of a fenced lineage: never sent. One past its send lease is uncertain, whatever the fence; one
    // still inside its lease belongs to its sender, which records the outcome itself. A voice reply with no first
    // audio was never heard. The outbox rows both text updates change are locked first, in id order, and so are the
    // rows both voice updates change (the outbox lock order, ChannelOutboxStore.ExpireSql).
    internal const string SettleDeliverySql = """
        WITH locked AS MATERIALIZED (
            SELECT id FROM channel_outbox
            WHERE id IN ((SELECT id FROM channel_outbox WHERE owner_user_id=@owner AND status='sending'
                    AND lease_until < clock_timestamp() ORDER BY lease_until, id LIMIT @batch)
                UNION ALL
                (SELECT id FROM channel_outbox WHERE owner_user_id=@owner AND status='queued'
                    AND NOT harness_channel_lineage_current(binding_id, route_generation, connection_generation)
                    ORDER BY created_at, id LIMIT @batch))
            ORDER BY id
            FOR UPDATE
        ), uncertain AS (
            UPDATE channel_outbox
            SET status='indeterminate', lease_until=NULL, dispatched_at=COALESCE(dispatched_at, clock_timestamp()),
                last_error='Harness lost this channel send when its route was fenced; delivery is unknown.',
                updated_at=clock_timestamp()
            WHERE id=ANY(ARRAY(SELECT id FROM locked)) AND status='sending' AND lease_until < clock_timestamp()
            RETURNING id, attempt_count
        ), uncertain_attempts AS (
            UPDATE channel_delivery_attempts attempt
            SET outcome='indeterminate', error='Harness lost this channel send when its route was fenced; delivery is unknown.',
                completed_at=clock_timestamp()
            FROM uncertain WHERE attempt.outbox_id=uncertain.id AND attempt.attempt_number=uncertain.attempt_count
              AND attempt.outcome='sending'
        ), fenced_text AS (
            UPDATE channel_outbox
            SET status='failed', presentation_pending=FALSE, lease_until=NULL,
                last_error='The channel route closed before this reply was sent; it was not sent.',
                updated_at=clock_timestamp()
            WHERE id=ANY(ARRAY(SELECT id FROM locked)) AND status='queued'
                AND NOT harness_channel_lineage_current(binding_id, route_generation, connection_generation)
            RETURNING 1
        ), voice_locked AS MATERIALIZED (
            SELECT id FROM channel_voice_outbox
            WHERE id IN ((SELECT id FROM channel_voice_outbox WHERE owner_user_id=@owner AND status='queued'
                    AND NOT harness_channel_lineage_current(binding_id, route_generation, connection_generation)
                    ORDER BY created_at, id LIMIT @batch)
                UNION ALL
                (SELECT id FROM channel_voice_outbox WHERE owner_user_id=@owner AND status='playing'
                    AND lease_until < clock_timestamp() ORDER BY lease_until, id LIMIT @batch))
            ORDER BY id
            FOR UPDATE
        ), fenced_voice AS (
            UPDATE channel_voice_outbox
            SET status='skipped', lease_until=NULL, completed_at=clock_timestamp(),
                last_error='The channel route closed before this reply was played; it was not played.',
                updated_at=clock_timestamp()
            WHERE id=ANY(ARRAY(SELECT id FROM voice_locked)) AND status='queued'
                AND NOT harness_channel_lineage_current(binding_id, route_generation, connection_generation)
            RETURNING 1
        ), lost_voice AS (
            UPDATE channel_voice_outbox
            SET status=CASE WHEN first_audio_at IS NULL THEN 'skipped' ELSE 'indeterminate' END, lease_until=NULL,
                last_error=CASE WHEN first_audio_at IS NULL
                    THEN 'The channel route closed before voice playback began; the response was not played.'
                    ELSE 'The channel route closed while voice playback was in progress; playback completion is unknown.' END,
                updated_at=clock_timestamp()
            WHERE id=ANY(ARRAY(SELECT id FROM voice_locked)) AND status='playing' AND lease_until < clock_timestamp()
            RETURNING 1
        )
        SELECT (SELECT count(*) FROM uncertain) + (SELECT count(*) FROM fenced_text) + (SELECT count(*) FROM fenced_voice)
             + (SELECT count(*) FROM lost_voice);
        """;

    // Wakes of a fenced lineage would only start fenced work, so they retire with it: removed, not marked delivered (a
    // delivery names the run that received it, and none did). After the batch's runs are cancelled, because boundary
    // delivery, steering, status observation and deletion lock a run before its wakes; the wakes are locked in the wake
    // lock order (ConversationWakeStore.LockConversationRunsAndWakesAsync) before any is removed.
    internal const string RetireWakesSql = """
        WITH locked AS MATERIALIZED (
            SELECT wake.id FROM conversation_wakes wake
            JOIN channel_inbound_events e ON e.id=wake.channel_origin_event_id AND e.owner_user_id=wake.owner_user_id
            WHERE wake.owner_user_id=@owner AND wake.delivered_at IS NULL
              AND NOT harness_channel_lineage_current(e.binding_id, e.route_generation, e.connection_generation)
            ORDER BY wake.wake_at, wake.created_at, wake.id LIMIT @batch
            FOR UPDATE OF wake
        )
        DELETE FROM conversation_wakes WHERE id=ANY(ARRAY(SELECT id FROM locked));
        """;

    /// <summary>
    /// One pass of the coordinated connection lifecycle (spec 9.4). A claimed row is leased, so a crash resumes
    /// after its lease; the row leaves only when its owner settled at the generation it was claimed at.
    /// Returns the rows finished.
    /// </summary>
    internal async Task<int> RunConnectionMaintenanceAsync(CancellationToken cancellationToken)
    {
        var finished = 0;
        while (await ClaimMaintenanceAsync(cancellationToken) is { } item)
        {
            try
            {
                if (item.SuspendReason is { } reason)
                    await SuspendBindingsAsync(item.Owner, item.Account, reason, cancellationToken);
                await SettleOwnerAsync(item.Owner, cancellationToken);
                await FinishMaintenanceAsync(item, null, cancellationToken);
                finished++;
            }
            catch (Exception failure) when (failure is NpgsqlException or TimeoutException)
            {
                await FinishMaintenanceAsync(item, failure.Message, CancellationToken.None);
                break;
            }
        }
        return finished;
    }

    private sealed record MaintenanceItem(Guid Account, Guid Owner, long Generation, string? SuspendReason);

    private async Task<MaintenanceItem?> ClaimMaintenanceAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE channel_connection_maintenance maintenance
            SET lease_until=clock_timestamp()+interval '2 minutes', attempt_count=attempt_count+1, updated_at=clock_timestamp()
            WHERE (account_id, owner_user_id) = (
                SELECT account_id, owner_user_id FROM channel_connection_maintenance
                WHERE lease_until IS NULL OR lease_until < clock_timestamp()
                ORDER BY created_at, account_id, owner_user_id
                FOR UPDATE SKIP LOCKED LIMIT 1)
            RETURNING account_id, owner_user_id, connection_generation, suspend_reason;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetString(3))
            : null;
    }

    // A generation advanced meanwhile keeps the row for another pass; a failure keeps it for after its lease.
    private async Task FinishMaintenanceAsync(MaintenanceItem item, string? error, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(error is null ? """
            DELETE FROM channel_connection_maintenance
            WHERE account_id=@account AND owner_user_id=@owner AND connection_generation=@generation;
            UPDATE channel_connection_maintenance SET lease_until=NULL, updated_at=clock_timestamp()
            WHERE account_id=@account AND owner_user_id=@owner;
            """ : """
            UPDATE channel_connection_maintenance SET last_error=left(@error, 1000), updated_at=clock_timestamp()
            WHERE account_id=@account AND owner_user_id=@owner;
            """, connection);
        command.Parameters.AddWithValue("account", item.Account);
        command.Parameters.AddWithValue("owner", item.Owner);
        command.Parameters.AddWithValue("generation", item.Generation);
        if (error is not null) command.Parameters.AddWithValue("error", error);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// What a crash may have left: an owner no longer eligible with a route still enabled is suspended; any
    /// owner with a route settles. Idle cost: one statement, then one per owner with a route. A pending Administrator
    /// is the owner of an upgraded instance before activation: demoted and disabled are what suspends (spec 10.3), and
    /// their events stay refused until then, so activating finds the routes as they were.
    /// </summary>
    internal async Task<int> SweepOwnersAsync(CancellationToken cancellationToken)
    {
        var settled = 0;
        await using (var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken))
        {
            var stranded = new List<Guid>();
            await using (var command = new NpgsqlCommand("""
                SELECT DISTINCT route.owner_user_id FROM channel_routes route
                JOIN users u ON u.id=route.owner_user_id
                WHERE route.enabled AND NOT (u.state IN ('active', 'pending') AND u.role='Administrator');
                """, connection))
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken)) stranded.Add(reader.GetGuid(0));
            foreach (var owner in stranded) await SuspendBindingsAsync(owner, null, "owner_ineligible", cancellationToken);
        }
        foreach (var owner in await ChannelOwners.AllWithChannelStateAsync(_connectionString, cancellationToken))
            settled += await SettleOwnerAsync(owner, cancellationToken);
        return settled;
    }

    // Serializes with what changes the owner's authority or purges them (AccountStore and AccountPurge take FOR
    // UPDATE), with channel turn creation and message mutations (FOR UPDATE), admission (FOR SHARE) and other
    // settlements. Not FOR UPDATE: that also conflicts with the KEY SHARE every foreign-key reference to the
    // owner takes, so run persistence, which locks its run and then inserts rows referencing the owner, would
    // wait on this lock while this settlement waits on that run (40P01).
    private static async Task<bool> LockOwnerAsync(OwnerTransaction ownerDb, Guid owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@owner FOR NO KEY UPDATE", ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }
}

internal sealed class ChannelLifecycleWakeSignal : CoalescingWakeSignal;

/// <summary>Runs connection maintenance when woken and the crash sweep on its interval.</summary>
internal sealed class ChannelLifecycleWorker(
    ChannelRouteLifecycle lifecycle,
    ChannelLifecycleWakeSignal wakeSignal,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelLifecycleWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await lifecycle.RunConnectionMaintenanceAsync(stoppingToken);
                    await lifecycle.SweepOwnersAsync(stoppingToken);
                }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Channel lifecycle maintenance failed; retrying");
                }
                await wakeSignal.WaitAsync(SweepInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
