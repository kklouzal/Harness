using Npgsql;
using System.Text.Json.Serialization;

internal sealed record ChannelDirectoryEntry(string NativeConversationId, string Name, string Kind,
    [property: JsonRequired] int NativeType, string? ParentId, [property: JsonRequired] bool CanBind, string? AvailabilityNote);
internal sealed record ChannelDirectorySnapshot(string ScopeId, DateTime ObservedAt,
    IReadOnlyList<ChannelDirectoryEntry> Channels);
internal sealed record ChannelDirectoryUser(string NativeUserId, string? Username, string? DisplayName,
    string? Nickname, [property: JsonRequired] bool IsBot, string? AvatarUrl);
internal sealed record ChannelDirectoryUsers(string ScopeId, string Query, DateTime ObservedAt,
    string MatchPolicy, IReadOnlyList<ChannelDirectoryUser> Users);

// Discovery supplies metadata; it never creates bindings or grants access.
internal interface IChannelDirectoryDiscoveryCapability
{
    Task<ChannelDirectorySnapshot> ReadDirectoryAsync(ChannelAccountContext account, string scopeId, CancellationToken token);
    Task<ChannelDirectoryUsers> SearchDirectoryUsersAsync(ChannelAccountContext account, string scopeId,
        string query, string? channelId, CancellationToken token);
}

internal static class ChannelDirectoryInput
{
    // ECMAScript String.trim: match the frontend and SDK, including U+FEFF and
    // excluding U+0085. Generic .NET Trim has a different whitespace contract.
    private static readonly char[] TrimCharacters = ['\u0009', '\u000a', '\u000b', '\u000c', '\u000d', '\u0020',
        '\u00a0', '\u1680', '\u2000', '\u2001', '\u2002', '\u2003', '\u2004', '\u2005', '\u2006', '\u2007',
        '\u2008', '\u2009', '\u200a', '\u2028', '\u2029', '\u202f', '\u205f', '\u3000', '\ufeff'];
    internal static string Normalize(string? value, string label, int maximum)
    {
        var result = value?.Trim(TrimCharacters);
        if (string.IsNullOrWhiteSpace(result) || result.Length > maximum || !TextBounds.IsPersistable(result))
            throw new ChannelManagementValidationException($"{label} must be nonblank valid text of at most {maximum} characters.");
        return result;
    }
}

internal static class ChannelDirectoryEndpoints
{
    internal static async Task<IResult> ReadAsync(Guid accountId, string? scopeId, HttpContext httpContext,
        IConfiguration configuration, CurrentIdentity identity, ChannelAdapterCatalog adapters, CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        string scope;
        try { scope = ChannelDirectoryInput.Normalize(scopeId, "Server ID", 500); }
        catch (ChannelManagementValidationException exception)
        { return Results.BadRequest(new { error = exception.Message }); }
        var read = await DiscoverAsync(configuration, adapters, accountId,
            (discovery, account) => discovery.ReadDirectoryAsync(account, scope, cancellationToken), cancellationToken);
        if (read.Value is not { } snapshot) return read.Refusal!;
        // A refreshed directory also refreshes the channel names the caller's own bindings in this server show.
        await ChannelBindingNames.RecordAsync(configuration, identity.User.Id, accountId, scope, snapshot.Channels, cancellationToken);
        return Results.Ok(snapshot);
    }

    internal static async Task<IResult> SearchUsersAsync(Guid accountId, string? scopeId, string? query, string? channelId,
        HttpContext httpContext, IConfiguration configuration, ChannelAdapterCatalog adapters,
        CancellationToken cancellationToken)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        string scope, prefix;
        string? channel = null;
        try
        {
            scope = ChannelDirectoryInput.Normalize(scopeId, "Server ID", 500);
            prefix = ChannelDirectoryInput.Normalize(query, "Member name prefix", 256);
            if (!string.IsNullOrEmpty(channelId)) channel = ChannelDirectoryInput.Normalize(channelId, "Channel ID", 500);
        }
        catch (ChannelManagementValidationException exception)
        { return Results.BadRequest(new { error = exception.Message }); }
        var read = await DiscoverAsync(configuration, adapters, accountId,
            (discovery, account) => discovery.SearchDirectoryUsersAsync(account, scope, prefix, channel, cancellationToken), cancellationToken);
        return read.Value is { } users ? Results.Ok(users) : read.Refusal!;
    }

    /// <summary>Why a directory read gave no metadata: the account is gone, cannot be asked now, has no directory, or Cloak refused the request.</summary>
    internal enum Failure { None, Missing, Offline, Unsupported, Refused }

    internal sealed record Read<T>(T? Value, Failure Failure, IResult? Refusal) where T : class;

    /// <summary>
    /// One directory read for a ready account, discarded when the account changed while it ran. Never throws for an
    /// account that cannot answer: the failure says why and carries the HTTP refusal the directory routes return.
    /// </summary>
    internal static async Task<Read<T>> DiscoverAsync<T>(IConfiguration configuration, ChannelAdapterCatalog adapters, Guid accountId,
        Func<IChannelDirectoryDiscoveryCapability, ChannelAccountContext, Task<T>> read, CancellationToken token) where T : class
    {
        var account = await ReadAccountAsync(configuration, accountId, token);
        if (account is null) return new(null, Failure.Missing, ApiErrors.NotFound("channel account"));
        if (!account.Enabled || !account.Authentication.IsReady())
            return new(null, Failure.Offline, Results.Conflict(new { error = "Enable and authenticate this channel account before discovering its directory." }));
        if (!adapters.TryResolveCapability<IChannelDirectoryDiscoveryCapability>(account.Context.Type, out var discovery))
            return new(null, Failure.Unsupported, Results.Conflict(new { error = "This channel adapter does not provide directory discovery." }));
        try
        {
            var response = await read(discovery!, account.Context);
            var current = await ReadAccountAsync(configuration, accountId, token);
            if (current is null || !current.Enabled || !current.Authentication.IsReady() || current.Revision != account.Revision)
                return new(null, Failure.Offline, Results.Conflict(new { error = "The channel account changed during discovery. Refresh and try again." }));
            return new(response, Failure.None, null);
        }
        catch (ChannelManagementValidationException exception)
        { return new(null, Failure.Refused, Results.BadRequest(new { error = exception.Message })); }
        catch (Exception exception) when (exception is ChannelAuthenticationUnavailableException or ChannelProtocolException
            || exception is OperationCanceledException && !token.IsCancellationRequested)
        {
            return new(null, Failure.Offline, Results.Json(new { error = "The channel directory is temporarily unavailable. Check the account connection and server access, then retry." },
                statusCode: 503));
        }
    }

    // Connections are instance configuration that every Administrator manages (the routes require Administrator), so
    // the account is read by ID alone; discovery returns native metadata only, never another owner's bindings.
    private sealed record Account(ChannelAccountContext Context, bool Enabled, ChannelAuthenticationState Authentication, long Revision);
    private static async Task<Account?> ReadAccountAsync(IConfiguration configuration, Guid account, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty."), token);
        await using var command = new NpgsqlCommand("""
            SELECT id, state_namespace, type, configuration::text, enabled, authentication_state, revision, connection_generation
            FROM channel_accounts WHERE id=@account AND retired_at IS NULL;
            """, connection);
        command.Parameters.AddWithValue("account", account);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return new(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), ChannelConfiguration.Parse(reader.GetString(3)), reader.GetInt64(7)),
            reader.GetBoolean(4), ChannelAuthenticationStates.Parse(reader.GetString(5)), reader.GetInt64(6));
    }
}
