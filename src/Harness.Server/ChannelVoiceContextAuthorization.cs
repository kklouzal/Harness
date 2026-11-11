using Npgsql;
using NpgsqlTypes;

// StopPhrases: the binding's voice stop words (ChannelVoiceStopWord), read with the authority so the stop word's cheap
// pre-check needs no read of its own.
internal sealed record ChannelVoiceContextAuthority(bool CanCollect, bool CanTrigger, ChannelRoute? Route = null,
    IReadOnlyList<string>? StopPhrases = null)
{
    internal Guid? OwnerUserId => Route?.OwnerUserId;
    internal ChannelVoiceContextRoute? ContextRoute => Route is { } route ? new(route.BindingId, route.Generation) : null;
}

// Room listening and agent-turn authorization have distinct scopes. Context may
// include any current participant, while only an enabled allowed user can trigger.
internal sealed class ChannelVoiceContextAuthorization(IConfiguration configuration)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    // The room's route names its owner; an address with no enabled route, no eligible owner, or a suspension of
    // that owner's bindings still pending there collects nothing. One connection: the route is read without an
    // owner, then the binding under that owner in a transaction of its own.
    private const string RouteSql = """
        SELECT route.binding_id, route.owner_user_id, route.generation, route.generation_started_at,
               route.enabled AND owner_account.state='active' AND owner_account.role='Administrator'
                 AND NOT EXISTS (SELECT 1 FROM channel_connection_maintenance pending
                     WHERE pending.account_id=route.account_id AND pending.owner_user_id=route.owner_user_id
                       AND pending.suspend_reason IS NOT NULL)
        FROM channel_routes route
        JOIN users owner_account ON owner_account.id=route.owner_user_id
        WHERE route.account_id=@account_id AND route.native_scope_id=@scope_id
          AND route.native_conversation_id=@conversation_id AND route.native_thread_id IS NULL;
        """;

    private const string BindingSql = """
        SELECT EXISTS (
            SELECT 1 FROM channel_allowed_users u
            WHERE u.binding_id=b.id AND u.owner_user_id=b.owner_user_id
              AND u.native_user_id=@user_id AND u.enabled),
            b.voice_stop_phrases
        FROM channel_accounts a
        INNER JOIN channel_bindings b
          ON b.account_id=a.id
        WHERE a.id=@account_id AND b.owner_user_id=@owner_user_id
          AND b.id=@binding_id AND b.route_generation=@route_generation
          AND a.type='cloak' AND a.enabled
          AND a.authentication_state IN ('not_required','authenticated')
          AND b.enabled AND b.native_available AND b.channel_mode='voice'
          AND b.conversation_kind='group' AND b.routing_mode='single'
          AND b.native_scope_id=@scope_id
          AND b.native_conversation_id=@conversation_id
          AND b.native_thread_id IS NULL
        LIMIT 1;
        """;

    internal async Task<ChannelVoiceContextAuthority> ReadAsync(
        ChannelAccountContext account,
        ChannelVoiceTarget target,
        string? nativeUserId,
        CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        ChannelRoute route;
        await using (var command = new NpgsqlCommand(RouteSql, connection))
        {
            command.Parameters.AddWithValue("account_id", account.Id);
            command.Parameters.AddWithValue("scope_id", target.ScopeId);
            command.Parameters.AddWithValue("conversation_id", target.ConversationId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || !reader.GetBoolean(4)) return new(false, false);
            route = new(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetDateTime(3), Enabled: true);
        }
        await using var scope = await OwnerDb.BeginOnAsync(connection, route.OwnerUserId, cancellationToken);
        await using (var command = new NpgsqlCommand(BindingSql, scope.Connection, scope.Transaction))
        {
            command.Parameters.AddWithValue("account_id", account.Id);
            command.Parameters.AddWithValue("owner_user_id", route.OwnerUserId);
            command.Parameters.AddWithValue("binding_id", route.BindingId);
            command.Parameters.AddWithValue("route_generation", route.Generation);
            command.Parameters.AddWithValue("scope_id", target.ScopeId);
            command.Parameters.AddWithValue("conversation_id", target.ConversationId);
            command.Parameters.Add("user_id", NpgsqlDbType.Text).Value = (object?)nativeUserId ?? DBNull.Value;
            ChannelVoiceContextAuthority authority = new(false, false);
            await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
                if (await reader.ReadAsync(cancellationToken))
                    authority = new(true, reader.GetBoolean(0), route,
                        reader.IsDBNull(1) ? ChannelVoiceStopWord.DefaultPhrases : reader.GetFieldValue<string[]>(1));
            await scope.CommitAsync(cancellationToken);
            return authority;
        }
    }
}
