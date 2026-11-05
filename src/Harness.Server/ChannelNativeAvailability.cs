using Npgsql;
using NpgsqlTypes;

// Native facts are authority; native_available/reason/observed_at are
// trigger-maintained API projections. Every observation advances ONLY the
// dimensions it actually certifies, strictly newer than that dimension's floor.
internal enum ChannelNativeAvailabilityState { Unknown, Available, Unavailable }

internal static class ChannelNativeAvailability
{
    // Runtime startup calls this once, after joining its previous native owner.
    // Current independent facts are authority, not an aggregate timestamp or an
    // in-memory epoch. Verification-only bridges do not emit runtime observations.
    internal static async Task<DateTime?> ReadObservedAtFloorAsync(string connectionString,
        Guid account, CancellationToken token)
    {
        DateTime? floor;
        await using (var connection = await SystemDb.OpenAsync(connectionString, token))
        await using (var scope = new NpgsqlCommand(
            "SELECT max(observed_at),COALESCE(bool_or(NOT isfinite(observed_at)),FALSE) FROM channel_native_scope_permissions WHERE account_id=@account",
            connection))
        {
            scope.Parameters.AddWithValue("account", account);
            await using var reader = await scope.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                throw new ChannelProtocolException("The native observation floor could not be read; startup is blocked.");
            if (reader.GetBoolean(1))
                throw new ChannelProtocolException("A stored native observation timestamp is not finite; startup is blocked without changing its authority.");
            floor = reader.IsDBNull(0) ? null : reader.GetDateTime(0);
        }
        foreach (var owner in await ChannelOwners.OfConnectionAsync(connectionString, account, token))
            if (await ReadOwnerObservedAtFloorAsync(connectionString, owner, account, token) is { } at && (floor is null || at > floor))
                floor = at;
        return floor;
    }

    private static async Task<DateTime?> ReadOwnerObservedAtFloorAsync(string connectionString,
        Guid owner, Guid account, CancellationToken token)
    {
        const string sql = """
            WITH observations AS (
                SELECT observation.at FROM channel_bindings binding
                CROSS JOIN LATERAL (VALUES(binding.native_scope_observed_at),(binding.native_conversation_observed_at),
                    (binding.native_subconversation_observed_at),(binding.native_type_observed_at),
                    (binding.native_other_observed_at)) observation(at)
                WHERE binding.owner_user_id=@owner AND binding.account_id=@account
                UNION ALL SELECT observation.at FROM channel_native_child_facts child
                    JOIN channel_bindings binding ON binding.id=child.binding_id AND binding.owner_user_id=child.owner_user_id
                    CROSS JOIN LATERAL (VALUES(child.native_observed_at),(child.native_blocker_observed_at)) observation(at)
                    WHERE binding.owner_user_id=@owner AND binding.account_id=@account
            )
            SELECT max(at),COALESCE(bool_or(NOT isfinite(at)),FALSE) FROM observations;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("account", account);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new ChannelProtocolException("The owned native observation floor could not be read; startup is blocked.");
        if (reader.GetBoolean(1))
            throw new ChannelProtocolException("A stored native observation timestamp is not finite; startup is blocked without changing its authority.");
        return reader.IsDBNull(0) ? null : reader.GetDateTime(0);
    }

    internal static async Task ApplyTopologyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid account, ChannelTopologyEvent observation, CancellationToken token)
    {
        var at = observation.OccurredAt ?? throw new ChannelProtocolException("Native topology observation has no timestamp.");
        ValidateTime(at);
        var dimension = observation.Kind.StartsWith("scope_", StringComparison.Ordinal) ? "scope"
            : observation.Kind.StartsWith("conversation_", StringComparison.Ordinal) ? "conversation"
            : observation.Kind.StartsWith("subconversation_", StringComparison.Ordinal) ? "subconversation" : null;
        if (dimension is null) return; // A group label is not an availability certificate.
        var available = !observation.Kind.EndsWith("_unavailable", StringComparison.Ordinal);
        var selector = "native_scope_id=@scope" + (dimension == "scope" ? "" : " AND native_conversation_id=@conversation");
        await LockBindingsAsync(connection, transaction, owner, account, selector,
            observation.NativeScopeId, observation.NativeConversationId, null, token);
        var target = dimension == "subconversation" ? selector + " AND native_thread_id=@thread AND routing_mode='single'" : selector;
        await using (var update = new NpgsqlCommand($"""
            UPDATE channel_bindings SET native_{dimension}_available=@available,
                native_{dimension}_observed_at=@observed,updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND account_id=@account AND {target}
                AND (native_{dimension}_observed_at IS NULL OR native_{dimension}_observed_at<@observed);
            """, connection, transaction))
        {
            AddAddress(update, owner, account, observation.NativeScopeId, observation.NativeConversationId, observation.NativeSubconversationId, at);
            update.Parameters.AddWithValue("available", available);
            await update.ExecuteNonQueryAsync(token);
        }
        if (dimension == "subconversation")
        {
            await using var fact = new NpgsqlCommand("""
                INSERT INTO channel_native_child_facts(owner_user_id,binding_id,native_subconversation_id,
                    native_available,native_observed_at)
                SELECT owner_user_id,id,@thread,@available,@observed FROM channel_bindings
                WHERE owner_user_id=@owner AND account_id=@account AND native_scope_id=@scope
                    AND native_conversation_id=@conversation AND routing_mode='subconversation'
                ON CONFLICT(owner_user_id,binding_id,native_subconversation_id) DO UPDATE
                SET native_available=EXCLUDED.native_available,native_observed_at=EXCLUDED.native_observed_at
                WHERE channel_native_child_facts.native_observed_at IS NULL
                    OR channel_native_child_facts.native_observed_at<EXCLUDED.native_observed_at;
                """, connection, transaction);
            AddAddress(fact, owner, account, observation.NativeScopeId, observation.NativeConversationId, observation.NativeSubconversationId, at);
            fact.Parameters.AddWithValue("available", available);
            await fact.ExecuteNonQueryAsync(token);
        }
    }

    internal static async Task ApplyCompleteBindingObservationAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid owner, Guid account, string? scope, string conversation,
        string? thread, bool available, string? reason, DateTime observedAt, CancellationToken token)
    {
        ValidateTime(observedAt);
        if (available && reason is not null || !available && reason is not (
            "conversation_unavailable" or "subconversation_unavailable" or "conversation_type_mismatch" or "view_permission_missing"))
            throw new ChannelProtocolException("Native binding visibility has inconsistent certificate metadata.");
        if (reason == "view_permission_missing")
        {
            if (scope is null) throw new ChannelProtocolException("Native scope permission failure has no scope identity.");
            await ApplyScopePermissionAsync(connection, transaction, account, scope, false, observedAt, token);
            return;
        }
        const string selector = "native_scope_id IS NOT DISTINCT FROM @scope AND native_conversation_id=@conversation AND native_thread_id IS NOT DISTINCT FROM @thread AND enabled";
        await LockBindingsAsync(connection, transaction, owner, account, selector, scope, conversation, thread, token);
        var metadata = reason != "view_permission_missing";
        var parentPresent = reason != "conversation_unavailable";
        var typeCertified = available || reason is "subconversation_unavailable" or "conversation_type_mismatch";
        var threadCertified = thread is not null && (available || reason == "subconversation_unavailable");
        await using var command = new NpgsqlCommand($"""
            UPDATE channel_bindings SET
                native_scope_available=CASE WHEN @metadata AND (native_scope_observed_at IS NULL OR native_scope_observed_at<@observed) THEN TRUE ELSE native_scope_available END,
                native_scope_observed_at=CASE WHEN @metadata AND (native_scope_observed_at IS NULL OR native_scope_observed_at<@observed) THEN @observed ELSE native_scope_observed_at END,
                native_conversation_available=CASE WHEN @metadata AND (native_conversation_observed_at IS NULL OR native_conversation_observed_at<@observed) THEN @parent_present ELSE native_conversation_available END,
                native_conversation_observed_at=CASE WHEN @metadata AND (native_conversation_observed_at IS NULL OR native_conversation_observed_at<@observed) THEN @observed ELSE native_conversation_observed_at END,
                native_subconversation_available=CASE WHEN @thread_certified AND (native_subconversation_observed_at IS NULL OR native_subconversation_observed_at<@observed) THEN @available ELSE native_subconversation_available END,
                native_subconversation_observed_at=CASE WHEN @thread_certified AND (native_subconversation_observed_at IS NULL OR native_subconversation_observed_at<@observed) THEN @observed ELSE native_subconversation_observed_at END,
                native_type_matches=CASE WHEN @type_certified AND (native_type_observed_at IS NULL OR native_type_observed_at<@observed) THEN @type_matches ELSE native_type_matches END,
                native_type_observed_at=CASE WHEN @type_certified AND (native_type_observed_at IS NULL OR native_type_observed_at<@observed) THEN @observed ELSE native_type_observed_at END,
                updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND account_id=@account AND {selector};
            """, connection, transaction);
        AddAddress(command, owner, account, scope, conversation, thread, observedAt);
        command.Parameters.AddWithValue("metadata", metadata);
        command.Parameters.AddWithValue("parent_present", parentPresent);
        command.Parameters.AddWithValue("type_certified", typeCertified);
        command.Parameters.AddWithValue("thread_certified", threadCertified);
        command.Parameters.AddWithValue("available", available);
        command.Parameters.AddWithValue("type_matches", reason != "conversation_type_mismatch");
        await command.ExecuteNonQueryAsync(token);
        // This exact parent/fixed-thread snapshot never updates dynamic children.
    }

    internal static async Task ApplyScopePermissionObservationAsync(string connectionString,
        Guid account, string scope, bool viewText, DateTime observedAt, CancellationToken token)
    {
        ValidateTime(observedAt);
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await ApplyScopePermissionAsync(connection, transaction, account, scope, viewText, observedAt, token);
        await transaction.CommitAsync(token);
    }

    // The fact belongs to the connection and reaches every owner's bindings there, atomically, through the one
    // function allowed to (harness_record_native_scope_permission). No grant is synthesized.
    private static async Task ApplyScopePermissionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid account, string scope, bool viewText, DateTime observedAt, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "SELECT harness_record_native_scope_permission(@account,@scope,@granted,@observed)", connection, transaction);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("granted", viewText);
        command.Parameters.AddWithValue("observed", observedAt.ToUniversalTime());
        await command.ExecuteNonQueryAsync(token);
    }

    internal static async Task ResetForBindingMutationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid bindingId, bool nativeTargetChanged, bool requiresFixedThreadProof, CancellationToken token)
    {
        if (!nativeTargetChanged) return;
        // Caller has already successfully resolved/validated the NEW exact parent
        // type. This is not a certificate for a configured fixed thread.
        await using var command = new NpgsqlCommand("""
            UPDATE channel_bindings SET native_scope_available=TRUE,native_scope_observed_at=clock_timestamp(),
                native_conversation_available=TRUE,native_conversation_observed_at=clock_timestamp(),
                native_subconversation_available=CASE WHEN @thread_proof AND native_thread_id IS NOT NULL THEN NULL ELSE TRUE END,
                native_subconversation_observed_at=clock_timestamp(),native_type_matches=TRUE,native_type_observed_at=clock_timestamp(),
                native_other_blocker=NULL,
                native_other_observed_at=NULL,native_legacy_reason=NULL,updated_at=clock_timestamp()
            WHERE id=@binding AND owner_user_id=@owner;
            DELETE FROM channel_native_child_facts WHERE binding_id=@binding AND owner_user_id=@owner;
            """, connection, transaction);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("thread_proof", requiresFixedThreadProof);
        await command.ExecuteNonQueryAsync(token);
    }

    internal static async Task<ChannelNativeAvailabilityState> ObserveChildPresenceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid bindingId, string nativeId, DateTime? occurredAt, CancellationToken token)
    {
        if (occurredAt is { } timestamp) ValidateTime(timestamp);
        // Parent binding is already locked by routing authorization. A missing
        // timestamp may establish an initial mapping, but NEVER revive an
        // existing negative/unknown fact or outrank its observation floor.
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_native_child_facts(owner_user_id,binding_id,native_subconversation_id,native_available,native_observed_at)
            VALUES(@owner,@binding,@native,TRUE,@observed)
            ON CONFLICT(owner_user_id,binding_id,native_subconversation_id) DO UPDATE
            SET native_available=TRUE,native_observed_at=EXCLUDED.native_observed_at
            WHERE EXCLUDED.native_observed_at IS NOT NULL AND (channel_native_child_facts.native_observed_at IS NULL
                OR channel_native_child_facts.native_observed_at<EXCLUDED.native_observed_at);
            SELECT CASE WHEN native_available IS TRUE AND native_blocker_reason IS NULL THEN 1
                WHEN native_available IS FALSE OR native_blocker_reason IS NOT NULL THEN 2 ELSE 0 END
            FROM channel_native_child_facts WHERE owner_user_id=@owner AND binding_id=@binding AND native_subconversation_id=@native;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("native", nativeId);
        command.Parameters.Add("observed", NpgsqlDbType.TimestampTz).Value = (object?)occurredAt ?? DBNull.Value;
        return await command.ExecuteScalarAsync(token) switch
        {
            1 => ChannelNativeAvailabilityState.Available,
            2 => ChannelNativeAvailabilityState.Unavailable,
            0 => ChannelNativeAvailabilityState.Unknown,
            _ => throw new ChannelProtocolException("The exact native child authority could not be read.")
        };
    }

    private static async Task LockBindingsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid account, string selector, string? scope, string? conversation, string? thread, CancellationToken token)
    {
        await using (var accountLock = new NpgsqlCommand(
            "SELECT id FROM channel_accounts WHERE id=@account FOR UPDATE", connection, transaction))
        {
            accountLock.Parameters.AddWithValue("account", account);
            if (await accountLock.ExecuteScalarAsync(token) is null) return;
        }
        await using var command = new NpgsqlCommand($"""
            SELECT count(*) FROM (SELECT id FROM channel_bindings
                WHERE owner_user_id=@owner AND account_id=@account AND {selector}
                ORDER BY id FOR UPDATE) locked;
            """, connection, transaction);
        AddAddress(command, owner, account, scope, conversation, thread, DateTime.UtcNow);
        _ = await command.ExecuteScalarAsync(token);
    }

    private static void AddAddress(NpgsqlCommand command, Guid owner, Guid account, string? scope,
        string? conversation, string? thread, DateTime at)
    {
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("account", account);
        command.Parameters.Add("scope", NpgsqlDbType.Text).Value = (object?)scope ?? DBNull.Value;
        command.Parameters.Add("conversation", NpgsqlDbType.Text).Value = (object?)conversation ?? DBNull.Value;
        command.Parameters.Add("thread", NpgsqlDbType.Text).Value = (object?)thread ?? DBNull.Value;
        command.Parameters.AddWithValue("observed", at.ToUniversalTime());
    }

    private static void ValidateTime(DateTime at)
    {
        if (at.Kind == DateTimeKind.Unspecified)
            throw new ChannelProtocolException("Native availability observation has an ambiguous timestamp.");
    }
}
