using Npgsql;
using NpgsqlTypes;

internal sealed record ChannelVoiceContextAuthority(bool CanCollect, bool CanTrigger, Guid? OwnerUserId = null);

// Room listening and agent-turn authorization have distinct scopes. Context may
// include any current participant, while only an enabled allowed user can trigger.
internal sealed class ChannelVoiceContextAuthorization(IConfiguration configuration)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<ChannelVoiceContextAuthority> ReadAsync(
        ChannelAccountContext account,
        ChannelVoiceTarget target,
        string? nativeUserId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1 FROM channel_allowed_users u
                WHERE u.binding_id=b.id AND u.owner_user_id=b.owner_user_id
                  AND u.native_user_id=@user_id AND u.enabled)
            FROM channel_accounts a
            INNER JOIN channel_bindings b
              ON b.account_id=a.id
            WHERE a.id=@account_id AND b.owner_user_id=@owner_user_id
              AND a.type='cloak' AND a.enabled
              AND a.authentication_state IN ('not_required','authenticated')
              AND b.enabled AND b.native_available AND b.channel_mode='voice'
              AND b.conversation_kind='group' AND b.routing_mode='single'
              AND b.native_scope_id=@scope_id
              AND b.native_conversation_id=@conversation_id
              AND b.native_thread_id IS NULL
            LIMIT 1;
            """;
        // The room's route names its owner; an address with no route or no eligible owner collects nothing.
        var route = await ChannelRouteAdmission.ResolveAsync(_connectionString, account.Id,
            new(target.ScopeId, target.ConversationId, null), cancellationToken);
        if (route is null || !route.Enabled || !await IsEligibleAsync(route.OwnerUserId, cancellationToken)) return new(false, false);
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, route.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", account.Id);
        command.Parameters.AddWithValue("owner_user_id", route.OwnerUserId);
        command.Parameters.AddWithValue("scope_id", target.ScopeId);
        command.Parameters.AddWithValue("conversation_id", target.ConversationId);
        command.Parameters.Add("user_id", NpgsqlDbType.Text).Value = (object?)nativeUserId ?? DBNull.Value;
        return await command.ExecuteScalarAsync(cancellationToken) is bool canTrigger
            ? new(true, canTrigger, route.OwnerUserId) : new(false, false);
    }

    private async Task<bool> IsEligibleAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT state='active' AND role='Administrator' FROM users WHERE id=@owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }
}
