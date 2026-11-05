using Npgsql;
using NpgsqlTypes;

internal enum ChannelConversationRotationStatus
{
    Started,
    Replayed,
    DeniedOrNotFound,
    RevisionConflict,
    RequestConflict,
    SubconversationRequired,
    Busy,
    ProviderUnavailable
}

// BranchName is the new conversation's branch when the binding codes in a project.
internal sealed record ChannelConversationRotation(
    Guid OwnerUserId,
    Guid AccountId,
    Guid BindingId,
    Guid AgentId,
    Guid PreviousConversationId,
    Guid ConversationId,
    long BindingRevision,
    DateTime CreatedAt,
    string? BranchName = null);

internal sealed record ChannelConversationRotationOutcome(
    ChannelConversationRotationStatus Status,
    ChannelConversationRotation? Rotation = null);

internal sealed record StartFreshChannelConversationRequest(
    Guid OwnerUserId,
    Guid AccountId,
    ChannelNativeAddress Address,
    string NativeUserId,
    string RequestKey);

internal interface IChannelConversationControl
{
    Task<ChannelConversationRotationOutcome> StartFreshFromChannelAsync(
        StartFreshChannelConversationRequest request,
        CancellationToken cancellationToken);

    Task<ChannelConversationRotationOutcome> StartFreshFromManagementAsync(
        Guid ownerUserId,
        Guid bindingId,
        long expectedBindingRevision,
        string requestKey,
        CancellationToken cancellationToken);
}

// Adapters translate provider-native commands (for example /new) into this stable
// operation. Core deliberately does not parse provider command syntax or send a reply.
internal sealed class ChannelConversationControl(IConfiguration configuration)
    : IChannelConversationControl
{
    internal const int MaxRequestKeyLength = 500;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    public async Task<ChannelConversationRotationOutcome> StartFreshFromChannelAsync(
        StartFreshChannelConversationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.OwnerUserId == Guid.Empty || request.AccountId == Guid.Empty)
            throw new ChannelManagementValidationException("Owner and channel account IDs are required.");
        var address = ChannelManagementValidation.ValidateNativeAddress(request.Address);
        var nativeUserId = ChannelManagementValidation.ValidateNativeIdentifier(
            request.NativeUserId, "Native user ID");
        var requestKey = ValidateRequestKey(request.RequestKey);

        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, request.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var binding = await LockAuthorizedBindingAsync(
            connection, transaction, request.OwnerUserId, request.AccountId, address, nativeUserId,
            cancellationToken);
        if (binding is null)
            return new(ChannelConversationRotationStatus.DeniedOrNotFound);
        return await RotateAsync(
            connection, transaction, binding, "inbound", requestKey,
            nativeUserId, null, cancellationToken);
    }

    public async Task<ChannelConversationRotationOutcome> StartFreshFromManagementAsync(
        Guid ownerUserId,
        Guid bindingId,
        long expectedBindingRevision,
        string requestKey,
        CancellationToken cancellationToken)
    {
        if (ownerUserId == Guid.Empty || bindingId == Guid.Empty)
            throw new ChannelManagementValidationException(
                "Owner and channel binding IDs are required.");
        if (expectedBindingRevision < 0)
            throw new ChannelManagementValidationException(
                "Expected revision must be non-negative.");
        requestKey = ValidateRequestKey(requestKey);

        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var binding = await LockOwnedBindingAsync(
            connection, transaction, ownerUserId, bindingId, cancellationToken);
        if (binding is null)
            return new(ChannelConversationRotationStatus.DeniedOrNotFound);
        if (binding.RoutingMode == "subconversation")
            return new(ChannelConversationRotationStatus.SubconversationRequired);

        // A successful request must remain replayable with its original revision. This
        // lookup therefore precedes optimistic-concurrency evaluation.
        var replay = await ReadReceiptAsync(
            connection, transaction, binding, "management", requestKey,
            cancellationToken);
        if (replay is not null)
            return replay.ExpectedBindingRevision == expectedBindingRevision
                && replay.NativeUserId is null
                ? new(ChannelConversationRotationStatus.Replayed, replay.Rotation)
                : new(ChannelConversationRotationStatus.RequestConflict);
        if (binding.Revision != expectedBindingRevision)
            return new(ChannelConversationRotationStatus.RevisionConflict);

        return await RotateAsync(
            connection, transaction, binding, "management", requestKey,
            null, expectedBindingRevision, cancellationToken, receiptAlreadyChecked: true);
    }

    private static async Task<ChannelConversationRotationOutcome> RotateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LockedBinding binding,
        string origin,
        string requestKey,
        string? nativeUserId,
        long? expectedBindingRevision,
        CancellationToken cancellationToken,
        bool receiptAlreadyChecked = false)
    {
        if (!receiptAlreadyChecked)
        {
            var replay = await ReadReceiptAsync(
                connection, transaction, binding, origin, requestKey, cancellationToken);
            if (replay is not null)
                return replay.NativeUserId == nativeUserId
                       && replay.ExpectedBindingRevision == expectedBindingRevision
                    ? new(ChannelConversationRotationStatus.Replayed, replay.Rotation)
                    : new(ChannelConversationRotationStatus.RequestConflict);
        }

        if (!await LockConversationAsync(
                connection, transaction, binding.OwnerUserId,
                binding.ConversationId, cancellationToken))
            return new(ChannelConversationRotationStatus.DeniedOrNotFound);
        if (await HasActiveWorkAsync(
                connection, transaction, binding.OwnerUserId,
                binding.ConversationId, cancellationToken))
            return new(ChannelConversationRotationStatus.Busy);

        // A coding binding starts a fresh branch from the project's current default branch;
        // the previous conversation keeps its branch (and any pull request) untouched.
        var conversationId = Guid.NewGuid();
        if (!await TryCloneBindingConversationAsync(
                connection, transaction, binding.OwnerUserId, binding.AgentId, binding.ProjectId,
                binding.ConversationId, conversationId,
                ConversationTitle(binding.DisplayName, conversationId), binding.DisplayName,
                cancellationToken))
            return new(ChannelConversationRotationStatus.ProviderUnavailable);

        long revision;
        if (binding.RoutingMode == "subconversation")
        {
            await using (var updateChild = new NpgsqlCommand("""
                UPDATE channel_binding_subconversations
                SET conversation_id=@conversation_id, revision=revision+1,
                    updated_at=clock_timestamp()
                WHERE binding_id=@binding_id AND owner_user_id=@owner_user_id
                  AND native_subconversation_id=@native_id;
                """, connection, transaction))
            {
                updateChild.Parameters.AddWithValue("conversation_id", conversationId);
                updateChild.Parameters.AddWithValue("binding_id", binding.Id);
                updateChild.Parameters.AddWithValue("owner_user_id", binding.OwnerUserId);
                updateChild.Parameters.AddWithValue(
                    "native_id", binding.NativeSubconversationId!);
                if (await updateChild.ExecuteNonQueryAsync(cancellationToken) != 1)
                    return new(ChannelConversationRotationStatus.DeniedOrNotFound);
            }
            await using var updateBinding = new NpgsqlCommand("""
                UPDATE channel_bindings
                SET revision=revision+1, updated_at=clock_timestamp()
                WHERE id=@binding_id AND owner_user_id=@owner_user_id
                RETURNING revision;
                """, connection, transaction);
            updateBinding.Parameters.AddWithValue("binding_id", binding.Id);
            updateBinding.Parameters.AddWithValue("owner_user_id", binding.OwnerUserId);
            revision = (long)(await updateBinding.ExecuteScalarAsync(cancellationToken))!;
        }
        else
        {
            await using var update = new NpgsqlCommand("""
                UPDATE channel_bindings
                SET conversation_id = @conversation_id,
                    revision = revision + 1,
                    updated_at = clock_timestamp()
                WHERE id = @binding_id AND owner_user_id = @owner_user_id
                RETURNING revision;
                """, connection, transaction);
            update.Parameters.AddWithValue("conversation_id", conversationId);
            update.Parameters.AddWithValue("binding_id", binding.Id);
            update.Parameters.AddWithValue("owner_user_id", binding.OwnerUserId);
            revision = (long)(await update.ExecuteScalarAsync(cancellationToken))!;
        }

        var rotationId = Guid.NewGuid();
        const string receiptSql = """
            INSERT INTO channel_conversation_rotations (
                id, owner_user_id, binding_id, origin, request_key,
                requested_by_native_user_id, expected_binding_revision,
                account_id, agent_id, previous_conversation_id, conversation_id,
                binding_revision)
            VALUES (
                @id, @owner_user_id, @binding_id, @origin, @request_key,
                @native_user_id, @expected_binding_revision,
                @account_id, @agent_id, @previous_conversation_id, @conversation_id,
                @binding_revision)
            RETURNING created_at;
            """;
        DateTime createdAt;
        await using (var receipt = new NpgsqlCommand(receiptSql, connection, transaction))
        {
            receipt.Parameters.AddWithValue("id", rotationId);
            receipt.Parameters.AddWithValue("owner_user_id", binding.OwnerUserId);
            receipt.Parameters.AddWithValue("binding_id", binding.Id);
            receipt.Parameters.AddWithValue("origin", origin);
            receipt.Parameters.AddWithValue("request_key", requestKey);
            receipt.Parameters.Add("native_user_id", NpgsqlDbType.Text).Value =
                (object?)nativeUserId ?? DBNull.Value;
            receipt.Parameters.Add("expected_binding_revision", NpgsqlDbType.Bigint).Value =
                (object?)expectedBindingRevision ?? DBNull.Value;
            receipt.Parameters.AddWithValue("account_id", binding.AccountId);
            receipt.Parameters.AddWithValue("agent_id", binding.AgentId);
            receipt.Parameters.AddWithValue(
                "previous_conversation_id", binding.ConversationId);
            receipt.Parameters.AddWithValue("conversation_id", conversationId);
            receipt.Parameters.AddWithValue("binding_revision", revision);
            createdAt = (DateTime)(await receipt.ExecuteScalarAsync(cancellationToken))!;
        }

        await transaction.CommitAsync(cancellationToken);
        return new(ChannelConversationRotationStatus.Started, new(
            binding.OwnerUserId, binding.AccountId, binding.Id, binding.AgentId,
            binding.ConversationId, conversationId, revision, createdAt,
            binding.ProjectId is null ? null : CodingSchema.BranchName(binding.DisplayName, conversationId)));
    }

    private static async Task<LockedBinding?> LockAuthorizedBindingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid accountId,
        ChannelNativeAddress address,
        string nativeUserId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT b.id, b.owner_user_id, b.account_id, b.agent_id,
                   COALESCE(sc.conversation_id,b.conversation_id), b.display_name,
                   b.revision, b.routing_mode, sc.native_subconversation_id, b.project_id
            FROM channel_accounts a
            INNER JOIN channel_bindings b
                ON b.account_id = a.id AND b.owner_user_id = a.owner_user_id
            LEFT JOIN channel_binding_subconversations sc
              ON sc.binding_id=b.id AND sc.owner_user_id=b.owner_user_id
             AND sc.native_subconversation_id=@native_thread_id
             AND b.routing_mode='subconversation'
            WHERE a.id = @account_id AND a.owner_user_id = @owner_user_id
              AND a.enabled
              AND a.authentication_state IN ('not_required', 'authenticated')
              AND b.enabled
              AND b.channel_mode='text'
              AND b.native_scope_id IS NOT DISTINCT FROM @native_scope_id
              AND b.native_conversation_id = @native_conversation_id
              AND ((b.routing_mode='single'
                    AND b.native_thread_id IS NOT DISTINCT FROM @native_thread_id)
                   OR (b.routing_mode='subconversation'
                       AND b.native_thread_id IS NULL
                       AND @native_thread_id IS NOT NULL AND sc.id IS NOT NULL))
              AND EXISTS (
                  SELECT 1 FROM channel_allowed_users u
                  WHERE u.binding_id = b.id
                    AND u.owner_user_id = b.owner_user_id
                    AND u.native_user_id = @native_user_id
                    AND u.enabled)
            FOR UPDATE OF a, b;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("account_id", accountId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.Add("native_scope_id", NpgsqlDbType.Text).Value =
            (object?)address.ScopeId ?? DBNull.Value;
        command.Parameters.AddWithValue("native_conversation_id", address.ConversationId);
        command.Parameters.Add("native_thread_id", NpgsqlDbType.Text).Value =
            (object?)address.ThreadId ?? DBNull.Value;
        command.Parameters.AddWithValue("native_user_id", nativeUserId);
        return await ReadLockedBindingAsync(command, cancellationToken);
    }

    private static async Task<LockedBinding?> LockOwnedBindingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid bindingId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, owner_user_id, account_id, agent_id,
                   conversation_id, display_name, revision, routing_mode, NULL::text, project_id
            FROM channel_bindings
            WHERE id = @binding_id AND owner_user_id = @owner_user_id
            FOR UPDATE;
            """, connection, transaction);
        command.Parameters.AddWithValue("binding_id", bindingId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        return await ReadLockedBindingAsync(command, cancellationToken);
    }

    private static async Task<LockedBinding?> ReadLockedBindingAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetGuid(3), reader.GetGuid(4), reader.GetString(5),
            reader.GetInt64(6), reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9));
    }

    private static async Task<RotationReceipt?> ReadReceiptAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        LockedBinding binding,
        string origin,
        string requestKey,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT r.requested_by_native_user_id, r.expected_binding_revision,
                   r.account_id, r.agent_id, r.previous_conversation_id,
                   r.conversation_id, r.binding_revision, r.created_at, branch.branch_name
            FROM channel_conversation_rotations r
            LEFT JOIN project_branches branch
              ON branch.conversation_id = r.conversation_id AND branch.owner_user_id = r.owner_user_id
            WHERE r.owner_user_id = @owner_user_id
              AND r.binding_id = @binding_id
              AND r.origin = @origin
              AND r.request_key = @request_key;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", binding.OwnerUserId);
        command.Parameters.AddWithValue("binding_id", binding.Id);
        command.Parameters.AddWithValue("origin", origin);
        command.Parameters.AddWithValue("request_key", requestKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var nativeUserId = reader.IsDBNull(0) ? null : reader.GetString(0);
        long? expectedRevision = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        var rotation = new ChannelConversationRotation(
            binding.OwnerUserId, reader.GetGuid(2), binding.Id, reader.GetGuid(3),
            reader.GetGuid(4), reader.GetGuid(5), reader.GetInt64(6),
            reader.GetDateTime(7), reader.IsDBNull(8) ? null : reader.GetString(8));
        return new(nativeUserId, expectedRevision, rotation);
    }

    internal static async Task<bool> LockConversationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT 1 FROM conversations
            WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            FOR UPDATE;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    internal static async Task<bool> HasActiveWorkAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM runs
                WHERE owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id
                  AND status IN ('queued', 'running')
                UNION ALL
                SELECT 1 FROM exec_jobs
                WHERE owner_user_id = @owner_user_id
                  AND conversation_id = @conversation_id
                  AND (status IN ('queued', 'running')
                      OR (started_at IS NOT NULL AND process_settled_at IS NULL)));
            """, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal static async Task<bool> TryInsertConversationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid agentId,
        Guid conversationId,
        string title,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversations (id, owner_user_id, agent_id, title)
            SELECT @id, @owner_user_id, @agent_id, @title
            WHERE EXISTS (
                SELECT 1
                FROM provider_defaults d
                INNER JOIN providers p
                    ON p.id = d.default_chat_provider_id
                   AND p.owner_user_id = d.owner_user_id
                WHERE d.owner_user_id = @owner_user_id
                  AND p.enabled)
            RETURNING id;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("title", title);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    internal static async Task<bool> TryCloneConversationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid agentId,
        Guid sourceConversationId,
        Guid conversationId,
        string title,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversations (
                id, owner_user_id, agent_id, title,
                provider_id, selected_model, reasoning_effort)
            SELECT @id, @owner_user_id, @agent_id, @title,
                   source.provider_id, source.selected_model, source.reasoning_effort
            FROM conversations source
            INNER JOIN providers p
                ON p.id = source.provider_id
               AND p.owner_user_id = source.owner_user_id
            WHERE source.id = @source_conversation_id
              AND source.owner_user_id = @owner_user_id
              AND p.enabled
            RETURNING id;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("source_conversation_id", sourceConversationId);
        command.Parameters.AddWithValue("title", title);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>
    /// The conversation a binding creates (forum child, rotation, reassignment): a clone of the
    /// source conversation's provider, model and thinking selection and, for a coding binding, a
    /// coding conversation of <paramref name="projectId"/> whose branch is named after the binding.
    /// Database rows only; the branch ref and worktree are created lazily before the first run.
    /// False when the source's provider is unavailable.
    /// </summary>
    internal static async Task<bool> TryCloneBindingConversationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid agentId,
        Guid? projectId,
        Guid sourceConversationId,
        Guid conversationId,
        string title,
        string branchTitle,
        CancellationToken cancellationToken)
    {
        if (!await TryCloneConversationAsync(connection, transaction, ownerUserId, agentId,
                sourceConversationId, conversationId, title, cancellationToken))
            return false;
        await MakeCodingConversationAsync(connection, transaction, ownerUserId, agentId,
            projectId, conversationId, branchTitle, cancellationToken);
        return true;
    }

    // A coding binding's project is owner-consistent by foreign key, only ready projects can be
    // bound and project deletion is refused while bound, so a refusal here is an invariant failure.
    internal static async Task MakeCodingConversationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid agentId,
        Guid? projectId,
        Guid conversationId,
        string branchTitle,
        CancellationToken cancellationToken)
    {
        if (projectId is { } project && !await CodingStore.TryInsertCodingRowsAsync(connection, transaction,
                ownerUserId, project, conversationId, agentId, branchTitle, null, null, cancellationToken))
            throw new InvalidOperationException(
                "The channel binding's coding project is missing or not ready; no conversation was created.");
    }

    internal static string ConversationTitle(string displayName, Guid conversationId)
    {
        const int suffixLength = 11;
        var prefix = TextBounds.Truncate(displayName,
            ChannelManagementValidation.MaxBindingDisplayNameLength - suffixLength);
        return $"{prefix} · {conversationId:N}"[..(prefix.Length + suffixLength)];
    }

    internal static string SubconversationTitle(
        string displayName,
        string nativeSubconversationId,
        Guid conversationId)
    {
        var native = TextBounds.Truncate(nativeSubconversationId, 8);
        var conversation = conversationId.ToString("N")[..8];
        var suffix = $" · child {native} · {conversation}";
        var prefixLength = Math.Min(displayName.Length,
            ChannelManagementValidation.MaxBindingDisplayNameLength - suffix.Length);
        return TextBounds.Truncate(displayName, prefixLength) + suffix;
    }

    private static string ValidateRequestKey(string? requestKey) =>
        ChannelManagementValidation.ValidateRequiredText(
            requestKey, "Channel conversation request key", MaxRequestKeyLength);

    private sealed record LockedBinding(
        Guid Id,
        Guid OwnerUserId,
        Guid AccountId,
        Guid AgentId,
        Guid ConversationId,
        string DisplayName,
        long Revision,
        string RoutingMode,
        string? NativeSubconversationId,
        Guid? ProjectId);

    private sealed record RotationReceipt(
        string? NativeUserId,
        long? ExpectedBindingRevision,
        ChannelConversationRotation Rotation);
}
