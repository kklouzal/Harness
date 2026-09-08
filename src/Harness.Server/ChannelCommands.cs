using Npgsql;
using NpgsqlTypes;

internal sealed record ChannelCommandOutcome(
    bool Authorized,
    string Disposition,
    string? Response);

// Channel adapters translate native command syntax into an ingress kind. This
// service owns the provider-neutral authorization and conversation operations.
internal sealed class ChannelCommandService(
    IConfiguration configuration,
    ProviderAdapterCatalog providerAdapters,
    RunCancellationCoordinator cancellationCoordinator,
    AssistantDeltaBroadcaster broadcaster,
    ChannelTypingWakeSignal typingWakeSignal,
    ChannelActivityWakeSignal activityWakeSignal)
{
    private const string AuthorizedRouteSql = """
        SELECT b.id, b.display_name, c.id, c.title, c.provider_id,
               c.selected_model, c.reasoning_effort,
               p.id, p.owner_user_id, p.name, p.type, p.base_url, p.model,
               p.request_timeout_seconds, p.enabled, p.display_order,
               p.embedding_dimensions, p.configuration::text
        FROM channel_accounts a
        INNER JOIN channel_bindings b
          ON b.account_id=a.id AND b.owner_user_id=a.owner_user_id
        INNER JOIN channel_allowed_users u
          ON u.binding_id=b.id AND u.owner_user_id=b.owner_user_id
        LEFT JOIN channel_binding_subconversations sc
          ON sc.binding_id=b.id AND sc.owner_user_id=b.owner_user_id
         AND sc.native_subconversation_id=@thread_id
         AND b.routing_mode='subconversation'
        INNER JOIN conversations c
          ON c.id=COALESCE(sc.conversation_id,b.conversation_id)
         AND c.owner_user_id=b.owner_user_id
        INNER JOIN providers p
          ON p.id=c.provider_id AND p.owner_user_id=c.owner_user_id
        WHERE a.id=@account_id AND a.owner_user_id=@owner_user_id
          AND a.enabled AND a.authentication_state IN ('not_required','authenticated')
          AND b.enabled AND b.channel_mode='text'
          AND b.conversation_kind=@conversation_kind
          AND b.native_scope_id IS NOT DISTINCT FROM @scope_id
          AND b.native_conversation_id=@conversation_id
          AND ((b.routing_mode='single'
                AND b.native_thread_id IS NOT DISTINCT FROM @thread_id)
               OR (b.routing_mode='subconversation'
                   AND b.native_thread_id IS NULL AND @thread_id IS NOT NULL
                   AND sc.id IS NOT NULL))
          AND u.native_user_id=@user_id AND u.enabled
        """;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<ChannelCommandOutcome> ExecuteAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return receipt.Kind switch
        {
            "cancel" => await CancelAsync(receipt, cancellationToken),
            "status" => await StatusAsync(receipt, cancellationToken),
            "model" => await ModelAsync(receipt, cancellationToken),
            "think" => await ThinkAsync(receipt, cancellationToken),
            "help" => await HelpAsync(receipt, cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(receipt), receipt.Kind,
                "Unsupported channel command kind.")
        };
    }

    private async Task<ChannelCommandOutcome> HelpAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (await ReadAuthorizedRouteAsync(receipt, cancellationToken) is null)
            return Denied();
        return Completed("command_help",
            "Harness commands\n" +
            "/new — start a fresh conversation\n" +
            "/stop or /cancel — stop the active response\n" +
            "/model [exact-model-id] — show or select the model\n" +
            "/think [level|default] — show or select the thinking level\n" +
            "/status — show the current binding state\n" +
            "/help — show this message");
    }

    private async Task<ChannelCommandOutcome> StatusAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        var route = await ReadAuthorizedRouteAsync(receipt, cancellationToken);
        if (route is null) return Denied();
        var runStatus = await ReadActiveRunStatusAsync(
            route.OwnerUserId, route.ConversationId, cancellationToken) ?? "idle";
        return Completed("command_status",
            "Harness status\n" +
            $"Conversation: {route.BindingDisplayName}\n" +
            $"Provider: {route.Provider.Name}\n" +
            $"Model: {route.SelectedModel}\n" +
            $"Thinking: {DisplayReasoning(route.ReasoningEffort)}\n" +
            $"Run: {runStatus}");
    }

    private async Task<ChannelCommandOutcome> ModelAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        var discovered = await ReadAuthorizedRouteAsync(receipt, cancellationToken);
        if (discovered is null) return Denied();
        if (!discovered.Provider.Enabled)
            return Completed("command_provider_unavailable",
                $"The selected Harness provider \"{discovered.Provider.Name}\" is disabled.");

        var models = await TryListModelsAsync(discovered.Provider, cancellationToken);
        if (models is null)
            return Completed("command_provider_unavailable",
                $"Current model: \"{discovered.SelectedModel}\". The provider model catalog is temporarily unavailable.");
        if (receipt.Content is null)
            return Completed("command_model_listed",
                $"Current model: \"{discovered.SelectedModel}\". Available: {DisplayValues(models.Select(model => model.Id))}.");

        var selected = models.SingleOrDefault(model => string.Equals(
            model.Id, receipt.Content, StringComparison.Ordinal));
        if (selected is null)
            return Completed("command_model_rejected",
                $"Unknown model \"{receipt.Content}\". Available: {DisplayValues(models.Select(model => model.Id))}.");

        var outcome = await UpdateSelectionAsync(receipt, discovered, selected.Id,
            selected.DefaultReasoningEffort, cancellationToken);
        return outcome switch
        {
            SelectionUpdateStatus.Updated => Completed("command_model_selected",
                $"Harness model set to \"{selected.Id}\"; thinking {DisplayReasoning(selected.DefaultReasoningEffort)}."),
            SelectionUpdateStatus.Busy => Completed("command_conversation_busy",
                "The Harness conversation is still running. Stop it or wait before changing models."),
            SelectionUpdateStatus.Changed => Completed("command_selection_changed",
                "The Harness provider or conversation changed while models were loading. Try /model again."),
            _ => Denied()
        };
    }

    private async Task<ChannelCommandOutcome> ThinkAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        var discovered = await ReadAuthorizedRouteAsync(receipt, cancellationToken);
        if (discovered is null) return Denied();
        if (!discovered.Provider.Enabled)
            return Completed("command_provider_unavailable",
                $"The selected Harness provider \"{discovered.Provider.Name}\" is disabled.");
        var models = await TryListModelsAsync(discovered.Provider, cancellationToken);
        if (models is null)
            return Completed("command_provider_unavailable",
                $"Current thinking: {DisplayReasoning(discovered.ReasoningEffort)}. The provider model catalog is temporarily unavailable.");
        var model = models.SingleOrDefault(item => string.Equals(
            item.Id, discovered.SelectedModel, StringComparison.Ordinal));
        if (model is null)
            return Completed("command_model_unavailable",
                $"The current model \"{discovered.SelectedModel}\" is no longer present in the provider catalog.");
        var supported = model.SupportedReasoningEfforts ?? [];
        if (receipt.Content is null)
            return Completed("command_thinking_listed",
                $"Current thinking: {DisplayReasoning(discovered.ReasoningEffort)}. " +
                $"Available: {(supported.Count == 0 ? "default only" : DisplayValues(supported.Append("default")))}.");

        var reasoning = string.Equals(receipt.Content, "default", StringComparison.OrdinalIgnoreCase)
            ? model.DefaultReasoningEffort
            : supported.SingleOrDefault(value => string.Equals(
                value, receipt.Content, StringComparison.Ordinal));
        if (reasoning is null
            && !string.Equals(receipt.Content, "default", StringComparison.OrdinalIgnoreCase))
            return Completed("command_thinking_rejected",
                $"Unsupported thinking level \"{receipt.Content}\". Available: " +
                $"{(supported.Count == 0 ? "default" : DisplayValues(supported.Append("default")))}.");

        var outcome = await UpdateSelectionAsync(receipt, discovered,
            discovered.SelectedModel, reasoning, cancellationToken);
        return outcome switch
        {
            SelectionUpdateStatus.Updated => Completed("command_thinking_selected",
                $"Harness thinking set to {DisplayReasoning(reasoning)}."),
            SelectionUpdateStatus.Busy => Completed("command_conversation_busy",
                "The Harness conversation is still running. Stop it or wait before changing thinking."),
            SelectionUpdateStatus.Changed => Completed("command_selection_changed",
                "The Harness provider or conversation changed while thinking levels were loading. Try /think again."),
            _ => Denied()
        };
    }

    private async Task<ChannelCommandOutcome> CancelAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockOwnerAsync(connection, transaction, receipt.OwnerUserId, cancellationToken);
        var route = await ReadAuthorizedRouteAsync(
            receipt, connection, transaction, true, cancellationToken);
        if (route is null) return Denied();

        Guid? runId = null;
        await using (var active = new NpgsqlCommand("""
            SELECT id FROM runs
            WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
              AND status IN ('queued','running')
            ORDER BY created_at, id LIMIT 1 FOR UPDATE;
            """, connection, transaction))
        {
            active.Parameters.AddWithValue("owner_user_id", route.OwnerUserId);
            active.Parameters.AddWithValue("conversation_id", route.ConversationId);
            await using var reader = await active.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                runId = reader.GetGuid(0);
        }
        if (runId is null)
        {
            // An idle conversation can still have timers or detached jobs. Stop
            // their authority without deleting results or stopping the processes.
            await using var revoke = new NpgsqlCommand("""
                UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch + 1
                WHERE owner_user_id=@owner AND conversation_id=@conversation AND kind='ordinary';
                """, connection, transaction);
            revoke.Parameters.AddWithValue("owner", route.OwnerUserId);
            revoke.Parameters.AddWithValue("conversation", route.ConversationId);
            await revoke.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Completed("command_no_active_run",
                "No Harness response is currently active. Pending autonomous follow-ups were stopped.");
        }

        var mutation = await RunCancellationPersistence.CancelInTransactionAsync(
            connection, transaction, route.OwnerUserId, runId.Value, cancellationToken, suppressAutonomousWakes: true)
            ?? throw new InvalidOperationException(
                "The locked active channel run could not be cancelled.");
        await transaction.CommitAsync(cancellationToken);
        if (mutation.StartedAt is not null) cancellationCoordinator.Cancel(runId.Value);
        broadcaster.NotifyDurableStateChanged(route.OwnerUserId, route.ConversationId);
        broadcaster.Complete(route.OwnerUserId, route.ConversationId, runId.Value);
        typingWakeSignal.Signal();
        activityWakeSignal.Signal();
        return Completed("command_run_cancelled", "Stopped the active Harness response.");
    }

    private async Task<SelectionUpdateStatus> UpdateSelectionAsync(
        ChannelInboundReceipt receipt,
        AuthorizedRoute discovered,
        string model,
        string? reasoning,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockOwnerAsync(connection, transaction, receipt.OwnerUserId, cancellationToken);
        var current = await ReadAuthorizedRouteAsync(
            receipt, connection, transaction, true, cancellationToken);
        if (current is null) return SelectionUpdateStatus.Denied;
        if (current.ConversationId != discovered.ConversationId
            || current.Provider != discovered.Provider
            || current.SelectedModel != discovered.SelectedModel
            || current.ReasoningEffort != discovered.ReasoningEffort)
            return SelectionUpdateStatus.Changed;
        if (await HasActiveRunAsync(
                connection, transaction, current.OwnerUserId,
                current.ConversationId, cancellationToken))
            return SelectionUpdateStatus.Busy;

        await using var update = new NpgsqlCommand("""
            UPDATE conversations SET
                selected_model=@model, reasoning_effort=@reasoning
            WHERE id=@conversation_id AND owner_user_id=@owner_user_id;
            """, connection, transaction);
        update.Parameters.AddWithValue("model", model);
        update.Parameters.Add("reasoning", NpgsqlDbType.Text).Value =
            (object?)reasoning ?? DBNull.Value;
        update.Parameters.AddWithValue("conversation_id", current.ConversationId);
        update.Parameters.AddWithValue("owner_user_id", current.OwnerUserId);
        await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        broadcaster.NotifyDurableStateChanged(current.OwnerUserId, current.ConversationId);
        return SelectionUpdateStatus.Updated;
    }

    private async Task<AuthorizedRoute?> ReadAuthorizedRouteAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return await ReadAuthorizedRouteAsync(
            receipt, connection, null, false, cancellationToken);
    }

    private static async Task<AuthorizedRoute?> ReadAuthorizedRouteAsync(
        ChannelInboundReceipt receipt,
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        bool lockRows,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            AuthorizedRouteSql + (lockRows ? " FOR UPDATE OF b, c, p" : string.Empty),
            connection, transaction);
        AddRouteParameters(command, receipt);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(receipt.OwnerUserId, reader.GetGuid(0), reader.GetString(1),
            reader.GetGuid(2), reader.GetString(3), reader.GetGuid(4),
            reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
            ProviderConfig.Read(reader, 7));
    }

    private async Task<IReadOnlyList<ProviderModel>?> TryListModelsAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        try { return await providerAdapters.ListModelsAsync(provider, cancellationToken); }
        catch (Exception exception) when (IsProviderCapabilityFailure(exception, cancellationToken))
        {
            return null;
        }
    }

    private async Task<string?> ReadActiveRunStatusAsync(
        Guid ownerUserId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT status FROM runs
            WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
              AND status IN ('queued','running')
            ORDER BY created_at, id LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<bool> HasActiveRunAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM runs
              WHERE owner_user_id=@owner_user_id AND conversation_id=@conversation_id
                AND status IN ('queued','running'));
            """, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task LockOwnerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner_user_id FOR UPDATE", connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private static void AddRouteParameters(
        NpgsqlCommand command,
        ChannelInboundReceipt receipt)
    {
        command.Parameters.AddWithValue("account_id", receipt.AccountId);
        command.Parameters.AddWithValue("owner_user_id", receipt.OwnerUserId);
        command.Parameters.AddWithValue("conversation_kind", receipt.ConversationKind);
        ChannelInboxStore.AddNullableText(command, "scope_id", receipt.Address.ScopeId);
        command.Parameters.AddWithValue("conversation_id", receipt.Address.ConversationId);
        ChannelInboxStore.AddNullableText(command, "thread_id", receipt.Address.ThreadId);
        command.Parameters.AddWithValue("user_id", receipt.NativeUserId);
    }

    private static string DisplayReasoning(string? value) =>
        value is null ? "provider default" : $"\"{value}\"";

    private static string DisplayValues(IEnumerable<string> values)
    {
        var listed = values.Take(20).Select(value => $"\"{value}\"").ToArray();
        return listed.Length == 0 ? "none" : string.Join(", ", listed);
    }

    private static bool IsProviderCapabilityFailure(
        Exception exception,
        CancellationToken callerToken) =>
        exception is ProviderContextUnavailableException
            or ProviderUnavailableException
            or ProviderProtocolException
            or UnsupportedProviderCapabilityException
            or UnsupportedProviderTypeException
        || exception is OperationCanceledException && !callerToken.IsCancellationRequested;

    private static ChannelCommandOutcome Denied() =>
        new(false, "not_authorized", null);

    private static ChannelCommandOutcome Completed(string disposition, string response) =>
        new(true, disposition, response);

    private enum SelectionUpdateStatus { Updated, Denied, Busy, Changed }

    private sealed record AuthorizedRoute(
        Guid OwnerUserId,
        Guid BindingId,
        string BindingDisplayName,
        Guid ConversationId,
        string ConversationTitle,
        Guid ProviderId,
        string SelectedModel,
        string? ReasoningEffort,
        ProviderConfig Provider);
}
