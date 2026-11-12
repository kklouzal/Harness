using System.Collections.Concurrent;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The visible name of a binding's channel as the channel last listed it, so a binding's detail names its channel without
/// asking the channel each time it is shown (docs/channels.md#channel-names). It is stored on the binding (owner-private,
/// one per binding, gone with it) and is only ever matched to the binding's current channel ID: saving the binding takes
/// the name the save's own channel lookup returned, a directory read in the binding form refreshes the caller's bindings
/// in that server, opening a binding whose name is older than <see cref="Freshness"/> reads the directory once, and a
/// connection becoming ready fills in its account's missing or stale names in the background (<see cref="BackfillAsync"/>).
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

    // The binding's address and name as Stored reads them (columns 0-6), then its id.
    private const string StoredColumns = """
        account_id, native_scope_id, native_conversation_id, native_conversation_name, native_conversation_name_observed_at,
        COALESCE(native_conversation_name_observed_at > clock_timestamp() - @freshness, FALSE) AS fresh,
        CASE WHEN native_conversation_name_missed_at > clock_timestamp() - @miss_retry THEN native_conversation_name_miss END AS recent_miss,
        id
        """;

    private static Stored ReadStored(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetDateTime(4), reader.GetBoolean(5),
            reader.IsDBNull(6) ? null : reader.GetString(6));

    private static void AddAgeParameters(NpgsqlCommand command)
    {
        command.Parameters.AddWithValue("freshness", Freshness);
        command.Parameters.AddWithValue("miss_retry", MissRetry);
    }

    private static async Task<Stored?> ReadStoredAsync(IConfiguration configuration, Guid owner, Guid bindingId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(ConnectionString(configuration), owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT {StoredColumns} FROM channel_bindings WHERE id=@id AND owner_user_id=@owner;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", bindingId);
        command.Parameters.AddWithValue("owner", owner);
        AddAgeParameters(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadStored(reader) : null;
    }

    /// <summary>What one backfill did with the bindings that were due: named, left as they were (the channel's directory
    /// answered without them, or the adapter has none), or not read (the account could not be asked or refused).</summary>
    internal sealed record BackfillOutcome(int Filled, int Unchanged, int Failed);

    /// <summary>
    /// After a connection of the account becomes ready: the names its bindings would read on opening (a server channel,
    /// no current name, no miss within <see cref="MissRetry"/>), filled in with one directory read per server, through
    /// the read, storage and miss rules opening a binding uses. Only active Administrators' bindings, each owner's under
    /// their own scope. Once the account cannot be asked, the remaining servers are recorded offline without a read.
    /// </summary>
    internal static async Task<BackfillOutcome> BackfillAsync(IConfiguration configuration, ChannelAdapterCatalog adapters,
        Guid accountId, CancellationToken cancellationToken)
    {
        var due = new List<(Guid Owner, Guid Id, Stored Stored)>();
        foreach (var owner in await OwnersAsync(configuration, accountId, cancellationToken))
            due.AddRange((await ReadDueAsync(configuration, owner, accountId, cancellationToken))
                .Select(binding => (owner, binding.Id, binding.Stored)));
        int filled = 0, unchanged = 0, failed = 0;
        var offline = false;
        foreach (var scope in due.GroupBy(binding => binding.Stored.ScopeId!, StringComparer.Ordinal))
        {
            var read = offline ? null : await ChannelDirectoryEndpoints.DiscoverAsync(configuration, adapters, accountId,
                (discovery, account) => discovery.ReadDirectoryAsync(account, scope.Key, cancellationToken), cancellationToken);
            var failure = read?.Failure ?? ChannelDirectoryEndpoints.Failure.Offline;
            if (failure == ChannelDirectoryEndpoints.Failure.Unsupported) return new(0, due.Count, 0);
            if (failure != ChannelDirectoryEndpoints.Failure.None)
            {
                var refused = failure == ChannelDirectoryEndpoints.Failure.Refused;
                offline |= !refused;
                foreach (var binding in scope)
                    await RecordMissAsync(configuration, binding.Owner, binding.Id, binding.Stored, refused ? "unlisted" : "offline",
                        cancellationToken);
                failed += scope.Count();
                continue;
            }
            foreach (var owner in scope.Select(binding => binding.Owner).Distinct())
                await RecordAsync(configuration, owner, accountId, scope.Key, read!.Value!.Channels, cancellationToken);
            foreach (var binding in scope)
            {
                // As opening it would: the name the directory gave, or (re-addressed meanwhile) unlisted for the address read.
                if ((await ReadStoredAsync(configuration, binding.Owner, binding.Id, cancellationToken))?.Fresh == true) filled++;
                else
                {
                    unchanged++;
                    await RecordMissAsync(configuration, binding.Owner, binding.Id, binding.Stored, "unlisted", cancellationToken);
                }
            }
        }
        return new(filled, unchanged, failed);
    }

    // Active Administrators with a server-channel binding on the account: only they hold channel authority (spec 10.1).
    private static async Task<IReadOnlyList<Guid>> OwnersAsync(IConfiguration configuration, Guid accountId, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(ConnectionString(configuration), cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT u.id FROM users u
            WHERE u.state='active' AND u.role='Administrator'
              AND EXISTS (SELECT 1 FROM channel_bindings b
                          WHERE b.owner_user_id=u.id AND b.account_id=@account AND b.native_scope_id IS NOT NULL)
            ORDER BY u.id;
            """, connection);
        command.Parameters.AddWithValue("account", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var owners = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) owners.Add(reader.GetGuid(0));
        return owners;
    }

    // The owner's bindings on the account that opening would read the directory for.
    private static async Task<IReadOnlyList<(Guid Id, Stored Stored)>> ReadDueAsync(IConfiguration configuration, Guid owner, Guid accountId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(ConnectionString(configuration), owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT * FROM (SELECT {StoredColumns} FROM channel_bindings
                           WHERE owner_user_id=@owner AND account_id=@account AND native_scope_id IS NOT NULL) binding
            WHERE NOT binding.fresh AND binding.recent_miss IS NULL
            ORDER BY binding.id;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("account", accountId);
        AddAgeParameters(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var due = new List<(Guid, Stored)>();
        while (await reader.ReadAsync(cancellationToken)) due.Add((reader.GetGuid(7), ReadStored(reader)));
        return due;
    }

    private static string ConnectionString(IConfiguration configuration) => configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
}

/// <summary>The accounts whose connection just became ready, at most one pending entry each (the Cloak runtime asks once per
/// connection), for <see cref="ChannelBindingNameBackfill"/>.</summary>
internal sealed class ChannelBindingNameBackfillSignal : CoalescingWakeSignal
{
    private readonly ConcurrentDictionary<Guid, byte> _connected = new();

    internal void AccountConnected(Guid accountId)
    {
        _connected.TryAdd(accountId, 0);
        Signal();
    }

    internal IReadOnlyList<Guid> TakeConnectedAccounts()
    {
        var taken = new List<Guid>();
        foreach (var account in _connected.Keys)
            if (_connected.TryRemove(account, out _)) taken.Add(account);
        return taken;
    }
}

/// <summary>
/// Fills in channel names after a connection becomes ready (<see cref="ChannelBindingNames.BackfillAsync"/>), off the
/// connection's own path: the runtime only records the account. One attempt per request and no retry: whatever fails
/// stays as it was, and opening the binding reads it as before. One summary line per backfill that had names to fill.
/// </summary>
internal sealed class ChannelBindingNameBackfill(
    IConfiguration configuration,
    ChannelAdapterCatalog adapters,
    ChannelBindingNameBackfillSignal signal,
    DatabaseInitializationReadiness readiness,
    ILogger<ChannelBindingNameBackfill> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            while (true)
            {
                await signal.WaitAsync(Timeout.InfiniteTimeSpan, stoppingToken);
                foreach (var account in signal.TakeConnectedAccounts())
                {
                    try
                    {
                        var outcome = await ChannelBindingNames.BackfillAsync(configuration, adapters, account, stoppingToken);
                        if (outcome.Filled + outcome.Unchanged + outcome.Failed > 0 && logger.IsEnabled(LogLevel.Information))
                            logger.LogInformation(
                                "Channel names after a connection became ready: {Filled} filled, {Unchanged} unchanged, {Failed} failed",
                                outcome.Filled, outcome.Unchanged, outcome.Failed);
                    }
                    // Contained: names are display metadata, and a failed fill leaves the binding to the read on opening.
                    catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                    {
                        if (logger.IsEnabled(LogLevel.Warning))
                            logger.LogWarning(exception,
                                "Channel names could not be filled in after a connection became ready; they are read when a binding is opened");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
