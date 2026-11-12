using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The visible name of a binding's channel as the channel last listed it, so a binding's detail names its channel without
/// asking the channel each time it is shown (docs/channels.md#channel-names). It is stored on the binding (owner-private,
/// one per binding, gone with it) and is only ever matched to the binding's current channel ID: saving the binding takes
/// the name the save's own channel lookup returned, a directory read in the binding form refreshes the caller's bindings
/// in that server, and opening a binding whose name is older than <see cref="Freshness"/> reads the directory once.
/// Cloak sends no server names (SDK 0.7.1 lists servers by ID only), so only the channel's name is kept.
/// </summary>
internal static class ChannelBindingNames
{
    internal static readonly TimeSpan Freshness = TimeSpan.FromHours(1);
    /// <summary>After a read that gave no current name (offline or unlisted), opening the binding answers that outcome
    /// without asking the channel again for this long, so repeated opens cannot keep reading its directory.</summary>
    internal static readonly TimeSpan MissRetry = TimeSpan.FromMinutes(1);
    private const int MaximumName = 500;

    /// <summary>
    /// Schema 26: <c>channel_bindings.native_conversation_name</c> and when it was read. Both null until a name is known;
    /// existing bindings start without one and gain it when next opened, saved or seen in a directory read.
    /// </summary>
    internal const string SchemaSql = """
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS native_conversation_name text;
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS native_conversation_name_observed_at timestamp with time zone;
        DO $channel_names$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_native_conversation_name_check
                CHECK ((native_conversation_name IS NULL) = (native_conversation_name_observed_at IS NULL)
                    AND (native_conversation_name IS NULL OR (char_length(native_conversation_name) BETWEEN 1 AND 500
                        AND btrim(native_conversation_name) <> '')));
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $channel_names$;
        """;

    /// <summary>
    /// Schema 28: the last read that gave the binding's current channel no current name, why (<c>offline</c> or
    /// <c>unlisted</c>) and when, both null otherwise. A save, whose own lookup names the channel, clears it.
    /// </summary>
    internal const string MissSchemaSql = """
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS native_conversation_name_miss text;
        ALTER TABLE channel_bindings ADD COLUMN IF NOT EXISTS native_conversation_name_missed_at timestamp with time zone;
        DO $channel_name_miss$ BEGIN
            ALTER TABLE channel_bindings ADD CONSTRAINT channel_bindings_native_conversation_name_miss_check
                CHECK ((native_conversation_name_miss IS NULL) = (native_conversation_name_missed_at IS NULL)
                    AND (native_conversation_name_miss IS NULL OR native_conversation_name_miss IN ('offline','unlisted')));
        EXCEPTION WHEN duplicate_object THEN NULL;
        END $channel_name_miss$;
        """;

    /// <summary>A name worth showing, or null: a blank, oversized or unstorable name is no name.</summary>
    internal static string? Visible(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Length > MaximumName || !TextBounds.IsPersistable(name) ? null : name;

    /// <summary>
    /// Records the names of a server's channels on the owner's bindings to them, matched by current channel ID. The
    /// account row is share-locked first, the order every binding writer takes (account, then binding).
    /// </summary>
    internal static async Task RecordAsync(IConfiguration configuration, Guid ownerUserId, Guid accountId, string scopeId,
        IEnumerable<ChannelDirectoryEntry> channels, CancellationToken cancellationToken)
    {
        var named = channels.Select(channel => (channel.NativeConversationId, Name: Visible(channel.Name)))
            .Where(channel => channel.Name is not null).ToArray();
        if (named.Length == 0) return;
        await using var ownerDb = await OwnerDb.BeginAsync(ConnectionString(configuration), ownerUserId, cancellationToken);
        await using (var command = new NpgsqlCommand("""
            SELECT id FROM channel_accounts WHERE id=@account FOR SHARE;
            UPDATE channel_bindings b
            SET native_conversation_name=listed.name, native_conversation_name_observed_at=clock_timestamp()
            FROM unnest(@ids, @names) AS listed(id, name)
            WHERE b.owner_user_id=@owner AND b.account_id=@account AND b.native_scope_id=@scope
              AND b.native_conversation_id=listed.id;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("account", accountId);
            command.Parameters.AddWithValue("scope", scopeId);
            command.Parameters.Add("ids", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = named.Select(channel => channel.NativeConversationId).ToArray();
            command.Parameters.Add("names", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = named.Select(channel => channel.Name!).ToArray();
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await ownerDb.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// <c>GET /api/channel-bindings/{id}/channel-name</c>, read when a binding is opened: the stored name, read again from
    /// the channel's directory first when it is older than <see cref="Freshness"/>. <c>state</c> says what the name is:
    /// <c>current</c> (read within the hour), <c>offline</c> (the account cannot be asked now; the name, if any, is the
    /// last one known), <c>unlisted</c> (the directory answered without this channel), or <c>none</c> (no server channel,
    /// or an adapter without a directory). After an <c>offline</c> or <c>unlisted</c> read the same answer is given
    /// without a read for <see cref="MissRetry"/>. Never an ID.
    /// </summary>
    internal static async Task<IResult> ReadAsync(Guid bindingId, HttpContext httpContext, IConfiguration configuration,
        CurrentIdentity identity, ChannelAdapterCatalog adapters, CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        var owner = identity.User.Id;
        var stored = await ReadStoredAsync(configuration, owner, bindingId, cancellationToken);
        if (stored is null) return ApiErrors.NotFound("channel binding");
        if (stored.ScopeId is not { } scope) return Answer(stored, "none");
        if (stored.Fresh) return Answer(stored, "current");
        if (stored.RecentMiss is { } recent) return Answer(stored, recent);
        var read = await ChannelDirectoryEndpoints.DiscoverAsync(configuration, adapters, stored.AccountId,
            (discovery, account) => discovery.ReadDirectoryAsync(account, scope, cancellationToken), cancellationToken);
        switch (read.Failure)
        {
            case ChannelDirectoryEndpoints.Failure.Unsupported: return Answer(stored, "none");
            case ChannelDirectoryEndpoints.Failure.Refused: return await MissedAsync(stored, "unlisted");
            case not ChannelDirectoryEndpoints.Failure.None: return await MissedAsync(stored, "offline");
        }
        await RecordAsync(configuration, owner, stored.AccountId, scope, read.Value!.Channels, cancellationToken);
        // Read again: the name the directory gave, or (when the binding was re-addressed meanwhile) its new channel's.
        var current = await ReadStoredAsync(configuration, owner, bindingId, cancellationToken);
        if (current is null) return ApiErrors.NotFound("channel binding");
        return current.Fresh ? Answer(current, "current") : await MissedAsync(current, "unlisted");

        // Recorded for the address that was read (stored), answered with the binding as it is now.
        async Task<IResult> MissedAsync(Stored answer, string state)
        {
            await RecordMissAsync(configuration, owner, bindingId, stored, state, cancellationToken);
            return Answer(answer, state);
        }
    }

    // The miss is kept only for the address it concerns: a binding re-addressed meanwhile is left alone. Account, then
    // binding, as every binding writer locks them.
    private static async Task RecordMissAsync(IConfiguration configuration, Guid owner, Guid bindingId, Stored stored, string state,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(ConnectionString(configuration), owner, cancellationToken);
        await using (var command = new NpgsqlCommand("""
            SELECT id FROM channel_accounts WHERE id=@account FOR SHARE;
            UPDATE channel_bindings
            SET native_conversation_name_miss=@state, native_conversation_name_missed_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND account_id=@account
              AND native_scope_id=@scope AND native_conversation_id=@conversation;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            command.Parameters.AddWithValue("account", stored.AccountId);
            command.Parameters.AddWithValue("state", state);
            command.Parameters.AddWithValue("id", bindingId);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("scope", stored.ScopeId!);
            command.Parameters.AddWithValue("conversation", stored.ConversationId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await ownerDb.CommitAsync(cancellationToken);
    }

    private static IResult Answer(Stored stored, string state) =>
        Results.Ok(new { name = stored.Name, observedAt = stored.ObservedAt, state });

    // RecentMiss: why the last read within MissRetry gave no current name, or null.
    private sealed record Stored(Guid AccountId, string? ScopeId, string ConversationId, string? Name, DateTime? ObservedAt, bool Fresh,
        string? RecentMiss);

    private static async Task<Stored?> ReadStoredAsync(IConfiguration configuration, Guid owner, Guid bindingId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(ConnectionString(configuration), owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT account_id, native_scope_id, native_conversation_id, native_conversation_name,
                   native_conversation_name_observed_at,
                   COALESCE(native_conversation_name_observed_at > clock_timestamp() - @freshness, FALSE),
                   CASE WHEN native_conversation_name_missed_at > clock_timestamp() - @miss_retry THEN native_conversation_name_miss END
            FROM channel_bindings WHERE id=@id AND owner_user_id=@owner;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", bindingId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("freshness", Freshness);
        command.Parameters.AddWithValue("miss_retry", MissRetry);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetDateTime(4), reader.GetBoolean(5),
            reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    private static string ConnectionString(IConfiguration configuration) => configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
}
