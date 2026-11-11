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
    // ECMAScript String.trim: match the frontend and SDK, including FEFF and
    // excluding0085. Generic .NET Trim has a different whitespace contract.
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
    internal static Task<IResult> ReadAsync(Guid accountId, string? scopeId, HttpContext httpContext,
        IConfiguration configuration, ChannelAdapterCatalog adapters, CancellationToken cancellationToken) =>
        ExecuteAsync(accountId, scopeId, null, null, false, httpContext, configuration, adapters, cancellationToken);

    internal static Task<IResult> SearchUsersAsync(Guid accountId, string? scopeId, string? query, string? channelId,
        HttpContext httpContext, IConfiguration configuration, ChannelAdapterCatalog adapters,
        CancellationToken cancellationToken) =>
        ExecuteAsync(accountId, scopeId, query, channelId, true, httpContext, configuration, adapters, cancellationToken);

    private static async Task<IResult> ExecuteAsync(Guid accountId, string? scopeId, string? query, string? channelId,
        bool search, HttpContext httpContext, IConfiguration configuration,
        ChannelAdapterCatalog adapters, CancellationToken token)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        string scope, prefix = "";
        string? channel = null;
        try
        {
            scope = ChannelDirectoryInput.Normalize(scopeId, "Server ID", 500);
            if (search)
            {
                prefix = ChannelDirectoryInput.Normalize(query, "Member name prefix", 256);
                if (!string.IsNullOrEmpty(channelId)) channel = ChannelDirectoryInput.Normalize(channelId, "Channel ID", 500);
            }
        }
        catch (ChannelManagementValidationException exception)
        { return Results.BadRequest(new { error = exception.Message }); }
        var account = await ReadAccountAsync(configuration, accountId, token);
        if (account is null) return ApiErrors.NotFound("channel account");
        if (!account.Enabled || !account.Authentication.IsReady())
            return Results.Conflict(new { error = "Enable and authenticate this channel account before discovering its directory." });
        if (!adapters.TryResolveCapability<IChannelDirectoryDiscoveryCapability>(account.Context.Type, out var discovery))
            return Results.Conflict(new { error = "This channel adapter does not provide directory discovery." });
        try
        {
            object response = search
                ? await discovery!.SearchDirectoryUsersAsync(account.Context, scope, prefix, channel, token)
                : await discovery!.ReadDirectoryAsync(account.Context, scope, token);
            var current = await ReadAccountAsync(configuration, accountId, token);
            if (current is null || !current.Enabled || !current.Authentication.IsReady() || current.Revision != account.Revision)
                return Results.Conflict(new { error = "The channel account changed during discovery. Refresh and try again." });
            return Results.Ok(response);
        }
        catch (ChannelManagementValidationException exception)
        { return Results.BadRequest(new { error = exception.Message }); }
        catch (Exception exception) when (exception is ChannelAuthenticationUnavailableException or ChannelProtocolException
            || exception is OperationCanceledException && !token.IsCancellationRequested)
        { return Results.Json(new { error = "The channel directory is temporarily unavailable. Check the account connection and server access, then retry." }, statusCode: 503); }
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
