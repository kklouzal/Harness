using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The latest display name and username Harness has stored for a channel user, for an inbound event
/// that arrives without them. Cloak voice utterances carry only the bridge's cached names, and the
/// bridge's cache starts empty after a restart (the member list it could fill it from is not served
/// by the current Cloak backend), so without this a multi-user voice binding labels everyone
/// "unknown user" until each person sends a text message. Names from the same server are preferred.
/// Answers are cached briefly; a miss is cached too, so an unknown user costs one query per window. The
/// names are read from the room owner's private rows, so the cache is the owner's too (spec 11.2): another
/// owner's room on the same connection and server never reuses them.
/// </summary>
internal sealed class ChannelKnownNames(IConfiguration configuration, TimeProvider timeProvider)
{
    private const int MaximumEntries = 2_048;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly Dictionary<(Guid Owner, Guid Account, string? Scope, string User), (long At, string? Display, string? UserName)> _cache = [];
    private readonly Lock _gate = new();

    internal static string SchemaSql => """
        CREATE INDEX IF NOT EXISTS channel_inbound_events_known_name_idx
            ON channel_inbound_events (owner_user_id, account_id, native_user_id, created_at DESC)
            WHERE native_user_display_name IS NOT NULL OR native_user_name IS NOT NULL;
        """;

    internal async Task<(string? DisplayName, string? UserName)> ReadAsync(Guid ownerUserId, Guid accountId,
        string? scopeId, string nativeUserId, CancellationToken cancellationToken)
    {
        var key = (ownerUserId, accountId, scopeId, nativeUserId);
        lock (_gate)
            if (_cache.TryGetValue(key, out var cached) && timeProvider.GetElapsedTime(cached.At) < Lifetime)
                return (cached.Display, cached.UserName);
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT native_user_display_name, native_user_name
            FROM channel_inbound_events
            WHERE owner_user_id=@owner AND account_id=@account AND native_user_id=@user
              AND (native_user_display_name IS NOT NULL OR native_user_name IS NOT NULL)
            ORDER BY native_scope_id IS NOT DISTINCT FROM @scope DESC, created_at DESC
            LIMIT 1;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("user", nativeUserId);
        command.Parameters.Add("scope", NpgsqlDbType.Text).Value = (object?)scopeId ?? DBNull.Value;
        string? display = null, userName = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
            if (await reader.ReadAsync(cancellationToken))
            {
                display = reader.IsDBNull(0) ? null : reader.GetString(0);
                userName = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        lock (_gate)
        {
            if (_cache.Count >= MaximumEntries) _cache.Clear();
            _cache[key] = (timeProvider.GetTimestamp(), display, userName);
        }
        return (display, userName);
    }

    /// <summary>
    /// The same names for several users at once on the caller's owner-scoped connection (Audience's roster of silent voice
    /// participants), with the binding's allowed-user label of each: one round trip, uncached.
    /// </summary>
    internal static async Task<Dictionary<string, (string? Display, string? UserName, string? Allowed)>> ReadManyAsync(
        NpgsqlConnection connection, Guid ownerUserId, Guid accountId, string? scopeId, Guid bindingId, IReadOnlyCollection<string> nativeUserIds,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT ids.id, k.native_user_display_name, k.native_user_name,
                   (SELECT u.display_name FROM channel_allowed_users u
                    WHERE u.binding_id=@binding AND u.owner_user_id=@owner AND u.native_user_id=ids.id)
            FROM unnest(@ids::text[]) AS ids(id)
            LEFT JOIN LATERAL (
                SELECT e.native_user_display_name, e.native_user_name
                FROM channel_inbound_events e
                WHERE e.owner_user_id=@owner AND e.account_id=@account AND e.native_user_id=ids.id
                  AND (e.native_user_display_name IS NOT NULL OR e.native_user_name IS NOT NULL)
                ORDER BY e.native_scope_id IS NOT DISTINCT FROM @scope DESC, e.created_at DESC
                LIMIT 1) k ON TRUE;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("ids", nativeUserIds.ToArray());
        command.Parameters.Add("scope", NpgsqlDbType.Text).Value = (object?)scopeId ?? DBNull.Value;
        var names = new Dictionary<string, (string?, string?, string?)>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            names[reader.GetString(0)] = (reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3));
        return names;
    }
}
