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

    /// <summary>Names already observed on this server for other people present when the voice turn arrived.</summary>
    internal static async Task<IReadOnlyList<string>> ReadOtherPeopleAsync(NpgsqlConnection connection,
        ChannelInboundReceipt receipt, string? botId, IReadOnlySet<string> present, DateTime at, CancellationToken cancellationToken)
    {
        var bot = botId is null ? null : ChannelReplyRoster.NormalizedId(botId);
        var speaker = ChannelReplyRoster.NormalizedId(receipt.NativeUserId);
        var peers = present.Where(id =>
        {
            var normalized = ChannelReplyRoster.NormalizedId(id);
            return normalized != speaker && normalized != bot;
        }).ToArray();
        if (peers.Length == 0) return [];

        // Audible presence is established separately. Look up names in one owner-scoped batch, using only evidence
        // from this account and server that was already available when the target entered the inbox.
        await using var command = new NpgsqlCommand("""
            SELECT known.native_user_display_name, known.native_user_name
            FROM channel_inbound_events target
            CROSS JOIN unnest(@peers::text[]) AS member(id)
            CROSS JOIN LATERAL (
                SELECT e.native_user_display_name, e.native_user_name
                FROM channel_inbound_events e
                WHERE e.owner_user_id=target.owner_user_id AND e.account_id=target.account_id
                  AND e.native_scope_id=target.native_scope_id AND e.native_user_id=member.id
                  AND e.kind='message'
                  AND (e.native_user_display_name IS NOT NULL OR e.native_user_name IS NOT NULL)
                  AND e.payload_pruned_at IS NULL AND e.disposition IS DISTINCT FROM 'message_deleted'
                  AND e.created_at <= target.created_at AND COALESCE(e.occurred_at, e.created_at) <= @at
                ORDER BY e.created_at DESC, e.id DESC LIMIT 1
            ) known
            WHERE target.id=@event AND target.owner_user_id=@owner AND target.account_id=@account
              AND target.kind='message' AND target.channel_mode='voice' AND target.native_scope_id IS NOT NULL;
            """, connection);
        command.Parameters.AddWithValue("peers", peers);
        command.Parameters.Add("at", NpgsqlDbType.TimestampTz).Value = at;
        command.Parameters.AddWithValue("event", receipt.Id);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("account", receipt.AccountId);
        var names = new HashSet<string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            // These are bounded native names, used for literal matching. Transcript label formatting would
            // abbreviate or alter them, creating a cue for a name the participant never supplied.
            if (!reader.IsDBNull(0) && reader.GetString(0) is { Length: > 0 } display)
                names.Add(display);
            if (!reader.IsDBNull(1) && reader.GetString(1) is { Length: > 0 } username)
                names.Add(username);
        }
        return names.ToArray();
    }
}
