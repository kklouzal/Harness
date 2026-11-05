using Npgsql;
using NpgsqlTypes;

internal enum ChannelRoutePreparationStatus
{
    Ready,
    DeniedOrNotFound,
    ProviderUnavailable,
    NativeVisibilityPending,
    NativeUnavailable
}

internal sealed record ChannelRoutePreparation(
    ChannelRoutePreparationStatus Status,
    Guid? ConversationId = null,
    Guid? AgentId = null);

// Creates only the durable Harness-side child mapping. Provider-specific code
// decides which native identifier is a post/topic and emits it as ThreadId. A
// coding binding's child is a coding conversation of its project (database rows
// only; the branch and worktree are created lazily before its first run).
internal sealed class ChannelSubconversationRouter(IConfiguration configuration)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<ChannelRoutePreparation> EnsureAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, receipt.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        const string sql = """
            SELECT b.id, b.owner_user_id, b.agent_id, b.conversation_id,
                   b.display_name, b.routing_mode,b.native_available,
                   b.native_scope_available IS FALSE OR b.native_conversation_available IS FALSE
                     OR b.native_thread_id IS NOT NULL AND b.native_subconversation_available IS FALSE
                     OR b.native_type_matches IS FALSE OR b.native_other_blocker IS NOT NULL
                     OR EXISTS(SELECT 1 FROM channel_native_scope_permissions permission
                        WHERE permission.account_id=b.account_id
                            AND permission.native_scope_id=b.native_scope_id AND b.channel_mode='text' AND NOT permission.view_text),
                   b.project_id
            FROM channel_accounts a
            INNER JOIN channel_bindings b
              ON b.account_id=a.id
            INNER JOIN channel_allowed_users u
              ON u.binding_id=b.id AND u.owner_user_id=b.owner_user_id
            WHERE a.id=@account_id AND b.owner_user_id=@owner_user_id
              AND b.id=@binding_id AND b.route_generation=@route_generation
              AND a.connection_generation=@connection_generation
              AND a.enabled
              AND a.authentication_state IN ('not_required','authenticated')
              AND b.enabled AND b.channel_mode=@channel_mode
              AND b.conversation_kind=@conversation_kind
              AND b.native_scope_id IS NOT DISTINCT FROM @scope_id
              AND b.native_conversation_id=@conversation_id
              AND (
                (b.routing_mode='single'
                 AND b.native_thread_id IS NOT DISTINCT FROM @thread_id)
                OR
                (b.routing_mode='subconversation'
                 AND b.native_thread_id IS NULL AND @thread_id IS NOT NULL))
              AND u.native_user_id=@user_id AND u.enabled
            FOR UPDATE OF a, b;
            """;
        Guid bindingId;
        Guid ownerUserId;
        Guid agentId;
        Guid templateConversationId;
        string displayName;
        string routingMode;
        Guid? projectId;
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("account_id", receipt.AccountId);
            command.Parameters.Add("binding_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)receipt.BindingId ?? DBNull.Value;
            command.Parameters.Add("route_generation", NpgsqlTypes.NpgsqlDbType.Bigint).Value = (object?)receipt.RouteGeneration ?? DBNull.Value;
            command.Parameters.Add("connection_generation", NpgsqlTypes.NpgsqlDbType.Bigint).Value = (object?)receipt.ConnectionGeneration ?? DBNull.Value;
            command.Parameters.AddWithValue("owner_user_id", receipt.OwnerUserId);
            command.Parameters.AddWithValue("conversation_kind", receipt.ConversationKind);
            AddNullable(command, "scope_id", receipt.Address.ScopeId);
            command.Parameters.AddWithValue("conversation_id", receipt.Address.ConversationId);
            AddNullable(command, "thread_id", receipt.Address.ThreadId);
            command.Parameters.AddWithValue("user_id", receipt.NativeUserId);
            command.Parameters.AddWithValue("channel_mode", receipt.ChannelMode);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new(ChannelRoutePreparationStatus.DeniedOrNotFound);
            bindingId = reader.GetGuid(0);
            ownerUserId = reader.GetGuid(1);
            agentId = reader.GetGuid(2);
            templateConversationId = reader.GetGuid(3);
            displayName = reader.GetString(4);
            routingMode = reader.GetString(5);
            projectId = reader.IsDBNull(8) ? null : reader.GetGuid(8);
            if (!reader.GetBoolean(6))
                return new(reader.GetBoolean(7) ? ChannelRoutePreparationStatus.NativeUnavailable
                    : ChannelRoutePreparationStatus.NativeVisibilityPending);
        }

        if (routingMode == "single")
        {
            await transaction.CommitAsync(cancellationToken);
            return new(ChannelRoutePreparationStatus.Ready,
                templateConversationId, agentId);
        }

        var nativeId = receipt.Address.ThreadId!;
        var childState = await ChannelNativeAvailability.ObserveChildPresenceAsync(connection, transaction,
            ownerUserId, bindingId, nativeId, receipt.OccurredAt, cancellationToken);
        if (childState != ChannelNativeAvailabilityState.Available)
        {
            // Commit the exact native observation (which may merely preserve a
            // newer denial), but never allocate a conversation behind it.
            await transaction.CommitAsync(cancellationToken);
            return new(childState == ChannelNativeAvailabilityState.Unknown
                ? ChannelRoutePreparationStatus.NativeVisibilityPending : ChannelRoutePreparationStatus.NativeUnavailable);
        }
        await using (var existing = new NpgsqlCommand("""
            SELECT conversation_id, native_available
            FROM channel_binding_subconversations
            WHERE owner_user_id=@owner_user_id AND binding_id=@binding_id
              AND native_subconversation_id=@native_id;
            """, connection, transaction))
        {
            existing.Parameters.AddWithValue("owner_user_id", ownerUserId);
            existing.Parameters.AddWithValue("binding_id", bindingId);
            existing.Parameters.AddWithValue("native_id", nativeId);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var existingConversationId = reader.GetGuid(0);
                var available = reader.GetBoolean(1);
                await reader.CloseAsync();
                if (!available)
                    return new(ChannelRoutePreparationStatus.DeniedOrNotFound);
                await transaction.CommitAsync(cancellationToken);
                return new(ChannelRoutePreparationStatus.Ready,
                    existingConversationId, agentId);
            }
        }

        var conversationId = Guid.NewGuid();
        if (!await ChannelConversationControl.TryCloneBindingConversationAsync(
                connection, transaction, ownerUserId, agentId, projectId,
                templateConversationId, conversationId,
                ChannelConversationControl.SubconversationTitle(
                    displayName, nativeId, conversationId),
                displayName, cancellationToken))
            return new(ChannelRoutePreparationStatus.ProviderUnavailable);

        await using (var insert = new NpgsqlCommand("""
            INSERT INTO channel_binding_subconversations (
                id, owner_user_id, binding_id, agent_id,
                native_subconversation_id, conversation_id)
            VALUES (
                @id, @owner_user_id, @binding_id, @agent_id,
                @native_id, @conversation_id);
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("owner_user_id", ownerUserId);
            insert.Parameters.AddWithValue("binding_id", bindingId);
            insert.Parameters.AddWithValue("agent_id", agentId);
            insert.Parameters.AddWithValue("native_id", nativeId);
            insert.Parameters.AddWithValue("conversation_id", conversationId);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(ChannelRoutePreparationStatus.Ready, conversationId, agentId);
    }

    private static void AddNullable(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(name, NpgsqlDbType.Text).Value =
            (object?)value ?? DBNull.Value;
}
