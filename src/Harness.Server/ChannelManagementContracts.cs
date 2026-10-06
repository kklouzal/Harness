using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal enum ChannelAuthenticationState
{
    NotRequired,
    Unconfigured,
    Authenticated,
    Invalid
}

internal static class ChannelAuthenticationStates
{
    internal static string ToStorage(this ChannelAuthenticationState state) => state switch
    {
        ChannelAuthenticationState.NotRequired => "not_required",
        ChannelAuthenticationState.Unconfigured => "unconfigured",
        ChannelAuthenticationState.Authenticated => "authenticated",
        ChannelAuthenticationState.Invalid => "invalid",
        _ => throw new InvalidOperationException("Unknown channel authentication state.")
    };

    internal static ChannelAuthenticationState Parse(string value) => value switch
    {
        "not_required" => ChannelAuthenticationState.NotRequired,
        "unconfigured" => ChannelAuthenticationState.Unconfigured,
        "authenticated" => ChannelAuthenticationState.Authenticated,
        "invalid" => ChannelAuthenticationState.Invalid,
        _ => throw new InvalidOperationException("Stored channel authentication state is invalid.")
    };

    internal static string ToApi(this ChannelAuthenticationState state) => state switch
    {
        ChannelAuthenticationState.NotRequired => "notRequired",
        ChannelAuthenticationState.Unconfigured => "unconfigured",
        ChannelAuthenticationState.Authenticated => "authenticated",
        ChannelAuthenticationState.Invalid => "invalid",
        _ => throw new InvalidOperationException("Unknown channel authentication state.")
    };

    internal static bool IsReady(this ChannelAuthenticationState state) =>
        state is ChannelAuthenticationState.NotRequired or ChannelAuthenticationState.Authenticated;
}

internal sealed record ChannelAccountContext(
    Guid Id,
    Guid OwnerUserId,
    string Type,
    JsonElement Configuration);

internal sealed record ChannelAuthenticationStatus(
    bool Authenticated,
    string? DisplayName = null);

internal static class ChannelAuthenticationContract
{
    internal static ChannelAuthenticationStatus Validate(
        ChannelAuthenticationStatus? status)
    {
        if (status is null
            || status.DisplayName is { } displayName
                && (string.IsNullOrWhiteSpace(displayName)
                    || displayName != displayName.Trim()
                    || displayName.Length > 500
                    || !TextBounds.IsPersistable(displayName)))
            throw new ChannelProtocolException(
                "Channel plugin returned invalid authentication metadata.");
        return status;
    }
}

internal sealed record ChannelNativeAddress(
    string? ScopeId,
    string ConversationId,
    string? ThreadId);

internal sealed record ChannelIngressRoute(
    Guid OwnerUserId,
    Guid AccountId,
    Guid BindingId,
    Guid AgentId,
    Guid ConversationId,
    string ChannelType,
    string ConversationKind);

internal sealed class ChannelIngressRouteResolver(IConfiguration configuration)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<ChannelIngressRoute?> ResolveAsync(
        Guid accountId,
        ChannelNativeAddress address,
        string nativeUserId,
        CancellationToken cancellationToken)
    {
        address = ChannelManagementValidation.ValidateNativeAddress(address);
        nativeUserId = ChannelManagementValidation.ValidateNativeIdentifier(
            nativeUserId, "Native user ID");

        const string sql = """
            SELECT a.owner_user_id, a.id, b.id, b.agent_id,
                   COALESCE(sc.conversation_id,b.conversation_id),
                   a.type, b.conversation_kind
            FROM channel_accounts a
            INNER JOIN channel_bindings b
                ON b.account_id = a.id AND b.owner_user_id = a.owner_user_id
            INNER JOIN channel_allowed_users u
                ON u.binding_id = b.id AND u.owner_user_id = b.owner_user_id
            LEFT JOIN channel_binding_subconversations sc
              ON sc.binding_id=b.id AND sc.owner_user_id=b.owner_user_id
             AND sc.native_subconversation_id=@native_thread_id
             AND b.routing_mode='subconversation'
            WHERE a.id = @account_id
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
              AND u.native_user_id = @native_user_id
              AND u.enabled;
            """;
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("account_id", accountId);
        command.Parameters.Add("native_scope_id", NpgsqlDbType.Text).Value =
            (object?)address.ScopeId ?? DBNull.Value;
        command.Parameters.AddWithValue("native_conversation_id", address.ConversationId);
        command.Parameters.Add("native_thread_id", NpgsqlDbType.Text).Value =
            (object?)address.ThreadId ?? DBNull.Value;
        command.Parameters.AddWithValue("native_user_id", nativeUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2),
            reader.GetGuid(3), reader.GetGuid(4), reader.GetString(5),
            reader.GetString(6));
    }
}

internal static class ChannelManagementValidation
{
    internal const int MaxNameLength = 100;
    internal const int MaxDisplayNameLength = 500;
    internal const int MaxBindingDisplayNameLength = 200;
    internal const int MaxNativeIdentifierLength = 500;
    internal const int MaxAllowedUsers = 1_000;

    internal static string ValidateRequiredText(
        string? value,
        string label,
        int maximum)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized) || !TextBounds.IsPersistable(normalized) || normalized.Length > maximum)
            throw new ChannelManagementValidationException(
                $"{label} must contain 1 to {maximum} characters after trimming.");
        return normalized;
    }

    internal static string? ValidateOptionalText(
        string? value,
        string label,
        int maximum)
    {
        if (value is null) return null;
        return ValidateRequiredText(value, label, maximum);
    }

    internal static string ValidateNativeIdentifier(string? value, string label) =>
        ValidateRequiredText(value, label, MaxNativeIdentifierLength);

    internal static ChannelNativeAddress ValidateNativeAddress(ChannelNativeAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return new(
            ValidateOptionalText(address.ScopeId, "Native scope ID", MaxNativeIdentifierLength),
            ValidateNativeIdentifier(address.ConversationId, "Native conversation ID"),
            ValidateOptionalText(address.ThreadId, "Native thread ID", MaxNativeIdentifierLength));
    }
}

internal sealed class ChannelManagementValidationException(string message)
    : ArgumentException(message);

internal sealed class ChannelProtocolException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

internal sealed class ChannelAuthenticationUnavailableException(
    string message,
    Exception? inner = null) : Exception(message, inner);

internal sealed class ChannelActivityNotRecoverableException(string message)
    : Exception(message);

internal sealed class ChannelAttachmentUnavailableException(
    string message,
    bool retryable,
    Exception? inner = null) : Exception(message, inner)
{
    internal bool Retryable { get; } = retryable;
}

internal sealed class ChannelAttachmentLimitException(string message)
    : Exception(message);
