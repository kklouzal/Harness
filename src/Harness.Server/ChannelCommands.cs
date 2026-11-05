using Npgsql;

// Status is the inbox outcome: "admitted" (the command ran and replied) or "failed".
internal sealed record ChannelCommandOutcome(
    bool Authorized,
    string Disposition,
    string? Response,
    string Status = "admitted");

// A text message that names a turn command: Turn is the expanded user turn to admit
// instead of the text, or Failure is the reply that replaces it. Contention defers it.
internal sealed record ChannelMessageCommand(
    CommandTurn? Turn,
    ChannelCommandOutcome? Failure,
    ConversationTurnAdmissionStatus? Contention = null);

// The channel surface of the command registry. Adapters translate native command
// syntax into a generic `command` inbound event (control commands: name and optional
// argument) or deliver "/name args" as message text (turn commands, templates); this
// service owns the provider-neutral authorization and the mapping of results.
internal sealed class ChannelCommandService(CommandRegistry registry)
{
    private const string AuthorizedRouteSql = """
        SELECT b.display_name, c.id, c.agent_id, ag.name,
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
        INNER JOIN agents ag
          ON ag.id=c.agent_id AND ag.owner_user_id=c.owner_user_id
        INNER JOIN providers p
          ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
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

    internal bool IsLongRunning(string name) => registry.FindBuiltIn(name) is { LongRunning: true };

    internal async Task<ChannelCommandOutcome> ExecuteAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (receipt.Kind != "command" || receipt.CommandName is null)
            throw new ArgumentOutOfRangeException(nameof(receipt), receipt.Kind,
                "Unsupported channel command kind.");
        var authority = new RouteAuthority(receipt);
        var execution = await registry.ExecuteAsync(authority,
            Request(receipt, receipt.CommandName, receipt.Content), cancellationToken, CommandKind.Control);
        // An unknown name, arguments for a command without one, or a turn command sent
        // as a control event is answered with help, as native argument errors are.
        if (execution.Status is CommandExecutionStatus.Unknown or CommandExecutionStatus.ArgumentsRejected)
            execution = await registry.ExecuteAsync(authority,
                Request(receipt, "help", null), cancellationToken, CommandKind.Control);
        return execution.Status switch
        {
            CommandExecutionStatus.Denied => Denied(),
            CommandExecutionStatus.Unavailable => new(true, "command_unavailable",
                $"/{execution.Definition!.Name} is not available in this conversation."),
            CommandExecutionStatus.Executed => Map(execution.Result!),
            var status => throw new InvalidOperationException($"Unexpected command execution '{status}'.")
        };
    }

    // Null when the text is an ordinary message: it does not name a command, or names
    // one that is not a turn command here (control names stay ordinary text, as before).
    internal async Task<ChannelMessageCommand?> ResolveMessageAsync(
        ChannelInboundReceipt receipt,
        CancellationToken cancellationToken)
    {
        if (receipt.Kind != "message" || receipt.ChannelMode != "text"
            || !CommandNames.TryParseInvocation(receipt.Content, out var name, out var arguments)
            || registry.FindBuiltIn(name) is { Kind: CommandKind.Control })
            return null;
        if (arguments is { Length: > CommandNames.MaximumArgumentsLength })
            return new(null, new(true, "command_arguments_rejected",
                $"/{name} arguments exceed {CommandNames.MaximumArgumentsLength} characters.", "failed"));
        var execution = await registry.ExecuteAsync(new RouteAuthority(receipt),
            Request(receipt, name, arguments), cancellationToken, CommandKind.Turn);
        switch (execution.Status)
        {
            case CommandExecutionStatus.Unknown:
            case CommandExecutionStatus.Denied:
                return null;
            case CommandExecutionStatus.Unavailable:
                return new(null, new(true, "command_unavailable",
                    $"/{name} is not available in this conversation.", "failed"));
            case CommandExecutionStatus.Executed when execution.Result!.Turn is { } turn:
                return new(turn, null);
            case CommandExecutionStatus.Executed when execution.Result!.Contention is { } contention:
                return new(null, null, contention);
            case CommandExecutionStatus.Executed:
                return new(null, Map(execution.Result!) with { Status = "failed" });
            default:
                throw new InvalidOperationException($"Unexpected command execution '{execution.Status}'.");
        }
    }

    private static CommandRequest Request(ChannelInboundReceipt receipt, string name, string? arguments) =>
        new(name, arguments,
            new(receipt.OwnerUserId, receipt.AccountId, receipt.Address, receipt.NativeUserId, receipt.EventKey),
            receipt.EventKey);

    private static ChannelCommandOutcome Map(CommandResult result) => result.Status switch
    {
        CommandStatus.Denied => Denied(),
        CommandStatus.Failed => new(true, result.Disposition, result.Message, "failed"),
        _ => new(true, result.Disposition, result.Message
            ?? throw new InvalidOperationException("A completed channel command must reply."))
    };

    private static ChannelCommandOutcome Denied() => new(false, "not_authorized", null);

    // The exact binding route of the invoking native user (allowed, enabled, text mode).
    private sealed class RouteAuthority(ChannelInboundReceipt receipt) : ICommandRouteAuthority
    {
        public CommandSurface Surface => CommandSurface.Channel;
        public Guid OwnerUserId => receipt.OwnerUserId;

        public async Task<CommandRoute?> ReadAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            bool lockRows,
            CancellationToken cancellationToken)
        {
            if (lockRows)
            {
                await using var owner = new NpgsqlCommand(
                    "SELECT 1 FROM users WHERE id=@owner_user_id FOR UPDATE", connection, transaction);
                owner.Parameters.AddWithValue("owner_user_id", receipt.OwnerUserId);
                await owner.ExecuteScalarAsync(cancellationToken);
            }
            await using var command = new NpgsqlCommand(
                AuthorizedRouteSql + (lockRows ? " FOR UPDATE OF b, c, p" : string.Empty),
                connection, transaction);
            command.Parameters.AddWithValue("account_id", receipt.AccountId);
            command.Parameters.AddWithValue("owner_user_id", receipt.OwnerUserId);
            command.Parameters.AddWithValue("conversation_kind", receipt.ConversationKind);
            ChannelInboxStore.AddNullableText(command, "scope_id", receipt.Address.ScopeId);
            command.Parameters.AddWithValue("conversation_id", receipt.Address.ConversationId);
            ChannelInboxStore.AddNullableText(command, "thread_id", receipt.Address.ThreadId);
            command.Parameters.AddWithValue("user_id", receipt.NativeUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            return new(receipt.OwnerUserId, reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
                reader.GetString(0), ProviderConfig.Read(reader, 6), reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), IsSubagentChild: false);
        }
    }
}
