using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

internal static partial class ChannelManagementEndpoints
{
    internal static IEndpointRouteBuilder MapChannelManagement(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/channel-accounts", ListAccountsAsync).RequireAdministrator();
        endpoints.MapPost("/api/channel-accounts", CreateAccountAsync).RequireAdministrator();
        endpoints.MapPut("/api/channel-accounts/{accountId:guid}", UpdateAccountAsync).RequireAdministrator();
        endpoints.MapPut(
            "/api/channel-accounts/{accountId:guid}/voice-follow-target",
            UpdateVoiceFollowTargetAsync).RequireAdministrator();
        endpoints.MapDelete("/api/channel-accounts/{accountId:guid}", DeleteAccountAsync).RequireAdministrator();
        endpoints.MapGet(
            "/api/channel-accounts/{accountId:guid}/authentication", ReadAuthenticationAsync).RequireAdministrator();
        endpoints.MapPut(
            "/api/channel-accounts/{accountId:guid}/authentication", ConfigureAuthenticationAsync).RequireAdministrator();
        endpoints.MapDelete(
            "/api/channel-accounts/{accountId:guid}/authentication", ClearAuthenticationAsync).RequireAdministrator();
        endpoints.MapGet(
            "/api/channel-accounts/{accountId:guid}/runtime", ReadRuntimeAsync).RequireAdministrator();
        endpoints.MapGet(
            "/api/channel-accounts/{accountId:guid}/routes", ReadRouteDiagnosticsAsync).RequireAdministrator();

        endpoints.MapGet("/api/channel-accounts/{accountId:guid}/directory", ChannelDirectoryEndpoints.ReadAsync).RequireAdministrator();
        endpoints.MapGet("/api/channel-accounts/{accountId:guid}/directory/users", ChannelDirectoryEndpoints.SearchUsersAsync).RequireAdministrator();
        endpoints.MapGet("/api/channel-bindings", ListBindingsAsync).RequireAdministrator();
        endpoints.MapGet("/api/channel-bindings/{bindingId:guid}/channel-name", ChannelBindingNames.ReadAsync).RequireAdministrator();
        ChannelInsightEndpoints.Map(endpoints);
        endpoints.MapGet("/api/channel-bindings/tools", () => Results.Ok(new
        {
            tools = ChannelToolSwitches.Catalog.Select(entry => new { name = entry.Name, group = entry.Group, label = entry.Label })
        })).RequireAdministrator();
        endpoints.MapPut("/api/channel-bindings/{bindingId:guid}/allowed-users", UpdateBindingAllowedUsersAsync).RequireAdministrator();
        endpoints.MapGet("/api/channel-bindings/{bindingId:guid}/voice/participants", ReadVoiceParticipantsAsync).RequireAdministrator();
        endpoints.MapPost("/api/channel-bindings", CreateBindingAsync).RequireAdministrator();
        endpoints.MapPut("/api/channel-bindings/{bindingId:guid}", UpdateBindingAsync).RequireAdministrator();
        endpoints.MapPost(
            "/api/channel-bindings/{bindingId:guid}/conversation",
            StartFreshConversationAsync).RequireAdministrator();
        endpoints.MapGet(
            "/api/channel-bindings/{bindingId:guid}/voice", ReadVoiceSessionAsync).RequireAdministrator();
        endpoints.MapGet(
            "/api/channel-bindings/{bindingId:guid}/voice/context", ReadVoiceContextAsync).RequireAdministrator();
        endpoints.MapPost(
            "/api/channel-bindings/{bindingId:guid}/voice/join", JoinVoiceSessionAsync).RequireAdministrator();
        endpoints.MapPost(
            "/api/channel-bindings/{bindingId:guid}/voice/leave", LeaveVoiceSessionAsync).RequireAdministrator();
        endpoints.MapDelete("/api/channel-bindings/{bindingId:guid}", DeleteBindingAsync).RequireAdministrator();
        return endpoints;
    }

    private static async Task<IResult> ReadRuntimeAsync(
        Guid accountId,
        HttpContext httpContext,
        IConfiguration configuration,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        // Polled by the Channels page. Settled events and deliveries are kept, so every count
        // visits only its partial index's rows (the *_attention / *_failed / work indexes),
        // never the account's history. Inbound and outbound counts are the caller's own: another
        // administrator's work on this connection is not theirs to see.
        const string sql = """
            SELECT a.id,
                   COALESCE(r.status, 'stopped'), r.bot_id, r.bot_display_name,
                   r.last_error, r.connected_at, r.updated_at,
                   (SELECT count(*)::integer FROM channel_inbound_events i
                    WHERE i.owner_user_id=@owner_user_id AND i.account_id=a.id
                      AND i.status IN ('received','processing')),
                   (SELECT count(*)::integer FROM channel_inbound_events i
                    WHERE i.owner_user_id=@owner_user_id AND i.account_id=a.id
                      AND i.status='failed' AND (i.failure_dismissed_at IS NULL OR i.failure_dismissed_at < i.updated_at)),
                   (SELECT count(*)::integer FROM channel_outbox o
                    WHERE o.account_id=a.id AND o.owner_user_id=@owner_user_id
                      AND o.status IN ('queued','sending')),
                   (SELECT count(*)::integer FROM channel_outbox o
                    WHERE o.account_id=a.id AND o.owner_user_id=@owner_user_id
                      AND o.status IN ('rejected','failed') AND (o.failure_dismissed_at IS NULL OR o.failure_dismissed_at < o.updated_at)),
                   (SELECT count(*)::integer FROM channel_outbox o
                    WHERE o.account_id=a.id AND o.owner_user_id=@owner_user_id
                      AND o.status='indeterminate' AND (o.failure_dismissed_at IS NULL OR o.failure_dismissed_at < o.updated_at)),
                   (SELECT count(*)::integer FROM channel_topology_events t
                    WHERE t.account_id=a.id
                      AND t.status IN ('received','processing')),
                   (SELECT count(*)::integer FROM channel_topology_events t
                    WHERE t.account_id=a.id
                      AND t.status='failed')
            FROM channel_accounts a
            LEFT JOIN channel_account_runtime r ON r.account_id=a.id
            WHERE a.id=@account_id AND a.retired_at IS NULL;
            """;
        await using var ownerDb = await OwnerScopeAsync(configuration, identity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("account_id", accountId);
        command.Parameters.AddWithValue("owner_user_id", identity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("channel account");
        return Results.Ok(new
        {
            accountId = reader.GetGuid(0),
            status = reader.GetString(1),
            botId = reader.IsDBNull(2) ? null : reader.GetString(2),
            botDisplayName = reader.IsDBNull(3) ? null : reader.GetString(3),
            lastError = reader.IsDBNull(4) ? null : reader.GetString(4),
            connectedAt = reader.IsDBNull(5) ? (DateTime?)null : reader.GetDateTime(5),
            updatedAt = reader.IsDBNull(6) ? (DateTime?)null : reader.GetDateTime(6),
            pendingInbound = reader.GetInt32(7),
            failedInbound = reader.GetInt32(8),
            queuedOutbound = reader.GetInt32(9),
            failedOutbound = reader.GetInt32(10),
            indeterminateOutbound = reader.GetInt32(11),
            pendingMaintenance = reader.GetInt32(12),
            failedMaintenance = reader.GetInt32(13)
        });
    }

    // Every route on a connection by opaque ID and status, including another administrator's and a closed one
    // whose owner is gone (spec 10.3). No agent, owner, address, project or transcript: those stay private.
    // Live routes come first, then the most recently closed, so closed ones never crowd a live one out.
    private static async Task<IResult> ReadRouteDiagnosticsAsync(
        Guid accountId,
        HttpContext httpContext,
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        await using var connection = await SystemDb.OpenAsync(ConnectionString(configuration), cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT route.binding_id, route.generation,
                   CASE WHEN NOT route.enabled THEN 'disabled'
                        WHEN owner_account.state='active' AND owner_account.role='Administrator' THEN 'enabled'
                        ELSE 'owner_ineligible' END,
                   NULL::timestamp with time zone AS closed_at
            FROM channel_routes route
            JOIN users owner_account ON owner_account.id=route.owner_user_id
            WHERE route.account_id=@account
            UNION ALL
            (SELECT tombstone.binding_id, tombstone.last_generation, 'closed', tombstone.closed_at
             FROM channel_route_tombstones tombstone
             WHERE tombstone.account_id=@account
             ORDER BY tombstone.closed_at DESC LIMIT 1000)
            ORDER BY closed_at DESC NULLS FIRST, binding_id LIMIT 1000;
            """, connection);
        command.Parameters.AddWithValue("account", accountId);
        var routes = new List<object>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            routes.Add(new { bindingId = reader.GetGuid(0), generation = reader.GetInt64(1), status = reader.GetString(2) });
        return Results.Ok(routes);
    }

    private static async Task<IResult> ListAccountsAsync(
        IConfiguration configuration,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT a.id, a.name, a.type, a.configuration::text,
                   a.authentication_state, a.authentication_display_name,
                   a.enabled, a.revision, a.created_at, a.updated_at,
                   count(b.id)::integer, a.voice_follow_target_user_id
            FROM channel_accounts a
            LEFT JOIN channel_bindings b
                ON b.account_id = a.id AND b.owner_user_id = @owner_user_id
            WHERE a.retired_at IS NULL
            GROUP BY a.id
            ORDER BY a.name, a.id;
            """;
        var accounts = new List<ChannelAccountResponse>();
        await using var ownerDb = await OwnerScopeAsync(configuration, identity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner_user_id", identity.User.Id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) accounts.Add(ReadAccount(reader));
        return Results.Ok(accounts);
    }

    private static async Task<IResult> CreateAccountAsync(
        CreateChannelAccountRequest request,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelPluginDescriptorCatalog plugins,
        CancellationToken cancellationToken)
    {
        if (!plugins.TryGet(request.Type, out var descriptor))
            return Invalid("Channel adapter type is not installed.");
        string name;
        try
        {
            name = ChannelManagementValidation.ValidateRequiredText(
                request.Name, "Name", ChannelManagementValidation.MaxNameLength);
        }
        catch (ChannelManagementValidationException exception)
        {
            return Invalid(exception.Message);
        }
        if (!ChannelConfiguration.TryNormalizePublic(
                descriptor, request.Configuration, out var normalized, out var error))
            return Invalid(error!);

        var accountId = Guid.NewGuid();
        var state = descriptor.Supports(ChannelCapabilities.Authentication)
            ? ChannelAuthenticationState.Unconfigured
            : ChannelAuthenticationState.NotRequired;
        const string sql = """
            INSERT INTO channel_accounts (
                id, created_by_user_id, name, type, configuration, authentication_state)
            VALUES (
                @id, @owner_user_id, @name, @type, @configuration::jsonb,
                @authentication_state)
            RETURNING id, name, type, configuration::text, authentication_state,
                      authentication_display_name, enabled, revision,
                      created_at, updated_at, 0, voice_follow_target_user_id;
            """;
        await using var ownerDb = await OwnerScopeAsync(configuration, identity.User.Id, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", accountId);
        command.Parameters.AddWithValue("owner_user_id", identity.User.Id);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("type", descriptor.Type);
        command.Parameters.AddWithValue("configuration", normalized!.Json);
        command.Parameters.AddWithValue("authentication_state", state.ToStorage());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return Results.Json(ReadAccount(reader), statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateAccountAsync(
        Guid accountId,
        UpdateChannelAccountRequest request,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        ChannelRuntimeWakeSignal channelRuntime,
        ChannelLifecycleWakeSignal lifecycle,
        CancellationToken cancellationToken)
    {
        if (request.ExpectedRevision < 0)
            return Invalid("Expected revision must be non-negative.");
        string name;
        try
        {
            name = ChannelManagementValidation.ValidateRequiredText(
                request.Name, "Name", ChannelManagementValidation.MaxNameLength);
        }
        catch (ChannelManagementValidationException exception)
        {
            return Invalid(exception.Message);
        }

        var current = await ReadAccountContextAsync(
            configuration, identity.User.Id, accountId, cancellationToken);
        if (current is null) return ApiErrors.NotFound("channel account");
        if (current.Revision != request.ExpectedRevision)
            return Conflict("Channel account changed since it was loaded. Refresh and try again.");
        if (!adapters.TryGetDescriptor(current.Type, out var descriptor))
            return Conflict("The channel adapter for this account is not installed.");
        if (!ChannelConfiguration.TryNormalizePublic(
                descriptor, request.Configuration, out var normalized, out var error))
            return Invalid(error!);
        var configurationChanged = !JsonElement.DeepEquals(
            current.Context.Configuration, ChannelConfiguration.Parse(normalized!.Json));
        if (request.Enabled && configurationChanged
            && descriptor.Supports(ChannelCapabilities.Authentication))
            return Conflict(
                "Changing channel configuration requires authentication to be configured again before enabling the account.");
        if (request.Enabled && !current.AuthenticationState.IsReady())
            return Conflict("Authenticate this channel account before enabling it.");

        try
        {
            return await WithAuthenticationSuspensionAsync(adapters, current.Context, async () =>
            {
                // Acquire native ownership before the account row lock: a reader's
                // final status callback must be able to complete during physical stop.
                ChannelAccountResponse response;
                await using (var ownerDb = await BeginOwnerAsync(configuration, identity.User.Id, cancellationToken))
                {
                    var connection = ownerDb.Connection;
                    var transaction = ownerDb.Transaction;
                    var locked = await ReadAccountContextAsync(
                    connection, transaction, accountId, true, cancellationToken);
                    if (locked is null) return ApiErrors.NotFound("channel account");
                    if (locked.Revision != request.ExpectedRevision)
                        return Conflict("Channel account changed since it was loaded. Refresh and try again.");
                    current = locked;
                    const string sql = """
                UPDATE channel_accounts
                SET name = @name,
                    configuration = @configuration::jsonb,
                    authentication_state = CASE
                        WHEN @invalidate_authentication THEN 'unconfigured'
                        ELSE authentication_state
                    END,
                    authentication_display_name = CASE
                        WHEN @invalidate_authentication THEN NULL
                        ELSE authentication_display_name
                    END,
                    enabled = CASE
                        WHEN @invalidate_authentication THEN FALSE
                        ELSE @enabled
                    END,
                    revision = revision + 1,
                    updated_at = clock_timestamp()
                WHERE id = @id AND retired_at IS NULL
                RETURNING id, name, type, configuration::text, authentication_state,
                          authentication_display_name, enabled, revision,
                          created_at, updated_at,
                          (SELECT count(*)::integer FROM channel_bindings
                           WHERE account_id = channel_accounts.id
                             AND owner_user_id = @owner_user_id),
                          voice_follow_target_user_id;
                """;
                    await using var command = new NpgsqlCommand(sql, connection, transaction);
                    command.Parameters.AddWithValue("id", accountId);
                    command.Parameters.AddWithValue("owner_user_id", identity.User.Id);
                    command.Parameters.AddWithValue("name", name);
                    command.Parameters.AddWithValue("configuration", normalized!.Json);
                    command.Parameters.AddWithValue("enabled", request.Enabled);
                    command.Parameters.AddWithValue(
                    "invalidate_authentication",
                    configurationChanged
                    && descriptor.Supports(ChannelCapabilities.Authentication));
                    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                    await reader.ReadAsync(cancellationToken);
                    response = ReadAccount(reader);
                    await reader.DisposeAsync();
                    await transaction.CommitAsync(cancellationToken);
                }
                if (configurationChanged
                && descriptor.Supports(ChannelCapabilities.Authentication))
                {
                    if (!adapters.TryResolveCapability<IChannelAuthenticationCapability>(
                        current.Type, out var authentication))
                        return Conflict(
                        "The channel adapter cannot clear credentials for the changed configuration.");
                    // The database is already fail-closed (disabled/unconfigured). Clear
                    // adapter-owned credentials afterward. Classify a failure only after
                    // the suspension owner has joined cleanup and preserved both faults.
                    await authentication!.ClearAuthenticationAsync(
                    current.Context, cancellationToken);
                }
                channelRuntime.Signal();
                lifecycle.Signal();
                return Results.Ok(response);
            }, cancellationToken, required: configurationChanged
                && descriptor.Supports(ChannelCapabilities.Authentication));
        }
        catch (Exception exception) when (AuthenticationUnavailable(exception, cancellationToken))
        { return AuthenticationUnavailableResult(); }
    }

    private static async Task<IResult> UpdateVoiceFollowTargetAsync(
        Guid accountId,
        UpdateVoiceFollowTargetRequest request,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelRuntimeWakeSignal channelRuntime,
        CancellationToken cancellationToken)
    {
        if (request.ExpectedRevision < 0)
            return Invalid("Expected revision must be non-negative.");
        string? targetUserId;
        try
        {
            targetUserId = string.IsNullOrWhiteSpace(request.UserId)
                ? null
                : ChannelManagementValidation.ValidateRequiredText(
                    request.UserId, "Cloak voice follow target user ID",
                    ChannelManagementValidation.MaxNativeIdentifierLength);
        }
        catch (ChannelManagementValidationException exception)
        {
            return Invalid(exception.Message);
        }

        await using var ownerDb = await BeginOwnerAsync(configuration, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var current = await ReadAccountContextAsync(
            connection, ownerDb.Transaction, accountId, false, cancellationToken);
        if (current is null) return ApiErrors.NotFound("channel account");
        if (current.Type != CloakChannelAdapter.Type)
            return Invalid("Voice following is available only for Cloak accounts.");

        const string sql = """
            UPDATE channel_accounts
            SET voice_follow_target_user_id=@target_user_id,
                revision=revision + 1,
                updated_at=clock_timestamp()
            WHERE id=@id AND retired_at IS NULL
              AND revision=@expected_revision
            RETURNING id, name, type, configuration::text, authentication_state,
                      authentication_display_name, enabled, revision,
                      created_at, updated_at,
                      (SELECT count(*)::integer FROM channel_bindings
                       WHERE account_id=channel_accounts.id
                         AND owner_user_id=@owner_user_id),
                      voice_follow_target_user_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", accountId);
        command.Parameters.AddWithValue("owner_user_id", identity.User.Id);
        command.Parameters.AddWithValue("expected_revision", request.ExpectedRevision);
        command.Parameters.Add("target_user_id", NpgsqlDbType.Text).Value =
            (object?)targetUserId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return Conflict("Channel account changed since it was loaded. Refresh and try again.");
        var response = ReadAccount(reader);
        await reader.DisposeAsync();
        await ownerDb.Transaction.CommitAsync(cancellationToken);
        channelRuntime.Signal();
        return Results.Ok(response);
    }

    private static async Task<IResult> DeleteAccountAsync(
        Guid accountId,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        ChannelLifecycleWakeSignal lifecycle,
        CancellationToken cancellationToken)
    {
        var current = await ReadAccountContextAsync(
            configuration, identity.User.Id, accountId, cancellationToken);
        if (current is null) return ApiErrors.NotFound("channel account");
        try
        {
            return await WithAuthenticationSuspensionAsync(adapters, current.Context, async () =>
            {
                // Fence first, for every owner, in one commit. The connection's generation ends here, so nothing
                // of any owner can be admitted or sent while its native state is being removed (spec 9.4).
                await using (var connection = await SystemDb.OpenAsync(ConnectionString(configuration), cancellationToken))
                {
                    await using var disable = new NpgsqlCommand("""
                UPDATE channel_accounts
                SET enabled = FALSE, revision = revision + 1,
                    connection_generation = connection_generation + 1,
                    updated_at = clock_timestamp()
                WHERE id = @id AND retired_at IS NULL;
                """, connection);
                    disable.Parameters.AddWithValue("id", accountId);
                    await disable.ExecuteNonQueryAsync(cancellationToken);
                }
                lifecycle.Signal();

                if (adapters.TryResolveCapability<IChannelAccountDeletionCapability>(
                    current.Type, out var accountDeletion))
                {
                    await accountDeletion!.DeleteAccountStateAsync(
                    current.Context, cancellationToken);
                }
                else if (current.AuthenticationState != ChannelAuthenticationState.NotRequired)
                {
                    if (!adapters.TryResolveCapability<IChannelAuthenticationCapability>(
                        current.Type, out var authentication))
                        return Conflict(
                        "Reinstall the channel adapter so its credentials can be cleared before deleting this account.");
                    await authentication!.ClearAuthenticationAsync(
                    current.Context, cancellationToken);
                }

                // The row stays as a tombstone: receipts, private history and other administrators' closed
                // bindings still refer to it, and none of that goes with the connection. Its credentials and
                // configuration do. Affected owners settle from the maintenance rows this update queues.
                await using (var connection = await SystemDb.OpenAsync(ConnectionString(configuration), cancellationToken))
                await using (var command = new NpgsqlCommand("""
            UPDATE channel_accounts
            SET retired_at = clock_timestamp(), enabled = FALSE, configuration = '{}'::jsonb,
                authentication_state = 'unconfigured', authentication_display_name = NULL,
                voice_follow_target_user_id = NULL, revision = revision + 1,
                connection_generation = connection_generation + 1,
                updated_at = clock_timestamp()
            WHERE id = @id AND retired_at IS NULL;
            DELETE FROM channel_native_scope_permissions WHERE account_id = @id;
            DELETE FROM channel_account_runtime WHERE account_id = @id;
            """, connection))
                {
                    command.Parameters.AddWithValue("id", accountId);
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                lifecycle.Signal();
                return Results.NoContent();
            }, cancellationToken);
        }
        catch (Exception exception) when (AuthenticationUnavailable(exception, cancellationToken))
        { return AuthenticationUnavailableResult(); }
    }

    private static async Task<IResult> ReadAuthenticationAsync(
        Guid accountId,
        HttpContext httpContext,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        var account = await ReadAccountContextAsync(
            configuration, identity.User.Id, accountId, cancellationToken);
        if (account is null) return ApiErrors.NotFound("channel account");
        if (!adapters.TryResolveCapability<IChannelAuthenticationCapability>(
                account.Type, out var authentication))
        {
            if (account.AuthenticationState == ChannelAuthenticationState.NotRequired)
                return Results.Ok(AuthenticationResponse(account, null));
            return UnsupportedAuthentication();
        }

        try
        {
            var status = ChannelAuthenticationContract.Validate(
                await authentication!.GetAuthenticationStatusAsync(
                    account.Context, cancellationToken));
            var persistence = await PersistAuthenticationStatusAsync(
                configuration, identity.User.Id, account, status,
                forceRevision: false, cancellationToken);
            account = persistence.Account;
            return Results.Ok(AuthenticationResponse(
                account, persistence.StatusApplied ? status : null));
        }
        catch (Exception exception) when (
            AuthenticationUnavailable(exception, cancellationToken))
        {
            return AuthenticationUnavailableResult();
        }
    }

    private static async Task<IResult> ConfigureAuthenticationAsync(
        Guid accountId,
        ConfigureChannelAuthenticationRequest request,
        HttpContext httpContext,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        ChannelLifecycleWakeSignal lifecycle,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        var account = await ReadAccountContextAsync(
            configuration, identity.User.Id, accountId, cancellationToken);
        if (account is null) return ApiErrors.NotFound("channel account");
        if (!adapters.TryResolveCapability<IChannelAuthenticationCapability>(
                account.Type, out var authentication))
            return UnsupportedAuthentication();
        if (account.Enabled)
            return Conflict(
                "Disable this channel account before replacing its authentication.");
        var descriptor = adapters.GetDescriptor(account.Type);
        if (!ChannelConfiguration.TryNormalizeCredentials(
                descriptor, request.Credentials, out var credentials, out var error))
            return Invalid(error!);

        try
        {
            return await WithAuthenticationSuspensionAsync(adapters, account.Context, async () =>
            {
                var current = await ReadAccountContextAsync(
                    configuration, identity.User.Id, accountId, cancellationToken);
                if (current is null) return ApiErrors.NotFound("channel account");
                if (current.Enabled || current.Revision != account.Revision)
                    return Conflict("Channel account changed before authentication could start. Refresh and disable it before replacing credentials.");
                var status = ChannelAuthenticationContract.Validate(
                    await authentication!.ConfigureAuthenticationAsync(
                        account.Context, credentials!, cancellationToken));
                account = (await PersistAuthenticationStatusAsync(
                    configuration, identity.User.Id, account, status,
                    forceRevision: true, cancellationToken)).Account;
                lifecycle.Signal();
                if (!status.Authenticated)
                    return Invalid("The channel adapter did not accept those credentials.");
                return Results.Ok(AuthenticationResponse(account, status));
            }, cancellationToken);
        }
        catch (Exception exception) when (
            AuthenticationUnavailable(exception, cancellationToken))
        {
            return AuthenticationUnavailableResult();
        }
    }

    private static async Task<IResult> ClearAuthenticationAsync(
        Guid accountId,
        HttpContext httpContext,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        ChannelLifecycleWakeSignal lifecycle,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        var account = await ReadAccountContextAsync(
            configuration, identity.User.Id, accountId, cancellationToken);
        if (account is null) return ApiErrors.NotFound("channel account");
        if (!adapters.TryResolveCapability<IChannelAuthenticationCapability>(
                account.Type, out var authentication))
            return UnsupportedAuthentication();

        try
        {
            return await WithAuthenticationSuspensionAsync(adapters, account.Context, async () =>
            {
                // Persist the fail-closed state before touching adapter-owned credentials.
                // If process shutdown or filesystem cleanup then fails, no new ingress or
                // outbound work can be authorized from the stale database state.
                const string sql = """
            UPDATE channel_accounts
            SET authentication_state = 'unconfigured',
                authentication_display_name = NULL,
                enabled = FALSE,
                connection_generation = connection_generation + 1,
                revision = revision + 1,
                updated_at = clock_timestamp()
            WHERE id = @id AND retired_at IS NULL;
            """;
                await using (var connection = await SystemDb.OpenAsync(ConnectionString(configuration), cancellationToken))
                await using (var command = new NpgsqlCommand(sql, connection))
                {
                    command.Parameters.AddWithValue("id", accountId);
                    if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                        return ApiErrors.NotFound("channel account");
                }
                lifecycle.Signal();
                await authentication!.ClearAuthenticationAsync(account.Context, cancellationToken);

                return Results.NoContent();
            }, cancellationToken);
        }
        catch (Exception exception) when (AuthenticationUnavailable(exception, cancellationToken))
        { return AuthenticationUnavailableResult(); }
    }

    private static async Task<IResult> ListBindingsAsync(
        IConfiguration configuration,
        CurrentIdentity identity,
        NodeDirectory nodes,
        CancellationToken cancellationToken)
    {
        var bindings = await ReadBindingsAsync(
            configuration, identity.User.Id, null, cancellationToken);
        return Results.Ok(await WithNodesAsync(identity.User.Id, bindings, nodes, cancellationToken));
    }

    private static async Task<IReadOnlyList<ChannelBindingResponse>> WithNodesAsync(Guid owner, IReadOnlyList<ChannelBindingResponse> bindings, NodeDirectory nodes, CancellationToken cancellationToken)
    {
        var summaries = await nodes.ReadAsync(owner, cancellationToken);
        return bindings.Select(binding => binding with { Node = NodeDirectory.Summary(binding.NodeId, summaries) }).ToArray();
    }

    private static IResult NodeRefused((string Code, string Message) refused) =>
        Results.BadRequest(new { error = refused.Message, code = refused.Code });

    private static async Task<Guid?> CurrentBindingNodeAsync(IConfiguration configuration, Guid owner, Guid bindingId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerScopeAsync(configuration, owner, cancellationToken);
        await using var command = new NpgsqlCommand("SELECT node_id FROM channel_bindings WHERE id=@id AND owner_user_id=@owner;", ownerDb.Connection);
        command.Parameters.AddWithValue("id", bindingId);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    private static async Task<IResult> CreateBindingAsync(
        SaveChannelBindingRequest request,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        IProviderRegistryReader providerRegistry,
        ProviderAdapterCatalog providerAdapters,
        ProviderPluginDescriptorCatalog providerPlugins,
        NodeDirectory nodes,
        CancellationToken cancellationToken)
    {
        if (!TryNormalizeBinding(request, out var input, out var error))
            return Invalid(error!);
        if (input!.AudienceThreshold.Value is not null && input.MultiUser is not true)
            return Invalid(ChannelAudienceAdmission.MultiUserOnlyError);
        if (request.NodeId.Set && await nodes.ValidateSelectionAsync(identity.User.Id, request.NodeId.Id, null, cancellationToken) is { } nodeRefused)
            return NodeRefused(nodeRefused);
        var providerValidation = await ValidateProviderSelectionAsync(
            request, providerRegistry, providerAdapters, providerPlugins,
            identity.User.Id, cancellationToken);
        if (providerValidation.Error is not null) return providerValidation.Error;

        var observedAccount = await ReadAccountContextAsync(
            configuration, identity.User.Id, request.AccountId, cancellationToken);
        if (observedAccount is null) return ApiErrors.NotFound("channel account");
        if (!observedAccount.Enabled || !observedAccount.AuthenticationState.IsReady())
            return Conflict("Enable and authenticate the channel account before adding a binding.");
        if (!adapters.TryGetDescriptor(observedAccount.Type, out var descriptor))
            return Conflict("The channel adapter for this account is not installed.");
        if (!TryValidateAdapterAddress(adapters, descriptor, input!, out input, out error))
            return Invalid(error!);
        var discovered = await ResolveBindingTopologyAsync(
            adapters, descriptor, observedAccount.Context, input!, cancellationToken);
        if (discovered.Error is not null) return discovered.Error;
        input = discovered.Input;
        if (!SupportsBinding(descriptor, input!))
            return Invalid(input!.ChannelMode == "voice"
                ? "This channel adapter does not support voice channels."
                : "This channel adapter does not support inbound text for that conversation kind.");

        await using var ownerDb = await BeginOwnerAsync(configuration, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockBindingOwnerAsync(connection, transaction, identity.User.Id, cancellationToken))
            return ApiErrors.NotFound("channel binding");
        var account = await ReadAccountContextAsync(
            connection, transaction, request.AccountId, true,
            cancellationToken);
        if (account is null) return ApiErrors.NotFound("channel account");
        if (account.Revision != observedAccount.Revision)
            return Conflict("Channel account changed while the channel was being inspected. Refresh and try again.");
        if (await AgentNameAsync(
                connection, transaction, identity.User.Id, request.AgentId, cancellationToken) is not { } agentName)
            return ApiErrors.NotFound("agent");
        if (StopPhraseNamingAgent(request.VoiceStopPhrases, agentName) is { } stopPhraseError) return stopPhraseError;
        var project = input.ProjectId is { } projectId
            ? await LockBindingProjectAsync(connection, transaction, identity.User.Id, projectId, cancellationToken)
            : null;
        if (ProjectError(input, project) is { } projectError) return projectError;

        var conversationId = Guid.NewGuid();
        var bindingId = Guid.NewGuid();
        try
        {
            var inserted = providerValidation.Selection is null && project is not null
                ? await TryInsertProjectConversationAsync(
                    connection, transaction, identity.User.Id, request.AgentId, project,
                    conversationId, input.DisplayName, cancellationToken)
                : await InsertConversationAsync(
                    connection, transaction, identity.User.Id, request.AgentId,
                    conversationId, input.DisplayName, providerValidation.Selection,
                    cancellationToken);
            if (!inserted)
                return providerValidation.Selection is not null ? ProviderSelectionConflict()
                    : project?.DefaultProviderId is not null ? ProjectProviderUnavailable()
                    : DefaultProviderUnavailable();
            await MakeCanonicalCodingConversationAsync(connection, transaction, identity.User.Id,
                request.AgentId, input, conversationId, cancellationToken);
            await InsertBindingAsync(
                connection, transaction, identity.User.Id, bindingId,
                request.AccountId, request.AgentId, conversationId, input,
                cancellationToken);
            await ChannelNativeAvailability.ResetForBindingMutationAsync(connection, transaction,
                identity.User.Id, bindingId, nativeTargetChanged: true,
                requiresFixedThreadProof: descriptor.BindingPresentation?.DiscoverTopology == true, cancellationToken);
            await ReplaceAllowedUsersAsync(
                connection, transaction, identity.User.Id, bindingId,
                input.AllowedUsers, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return AddressOccupied();
        }

        var created = await ReadBindingsAsync(
            configuration, identity.User.Id, bindingId, cancellationToken);
        return Results.Json((await WithNodesAsync(identity.User.Id, created, nodes, cancellationToken)).Single(), statusCode: StatusCodes.Status201Created);
    }

    // Whoever holds it: the holder's agent, owner, project and conversation are not this caller's to learn.
    private static IResult AddressOccupied() => Conflict("That native address is already occupied.");

    private static async Task<IResult> UpdateBindingAsync(
        Guid bindingId,
        SaveChannelBindingRequest request,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        IProviderRegistryReader providerRegistry,
        ProviderAdapterCatalog providerAdapters,
        ProviderPluginDescriptorCatalog providerPlugins,
        NodeDirectory nodes,
        ChannelRouteLifecycle lifecycle,
        CancellationToken cancellationToken)
    {
        if (request.ExpectedRevision is null or < 0)
            return Invalid("Expected revision must be non-negative.");
        if (!TryNormalizeBinding(request, out var input, out var error))
            return Invalid(error!);
        if (request.NodeId.Set && await nodes.ValidateSelectionAsync(identity.User.Id, request.NodeId.Id,
                await CurrentBindingNodeAsync(configuration, identity.User.Id, bindingId, cancellationToken), cancellationToken) is { } nodeRefused)
            return NodeRefused(nodeRefused);
        var providerValidation = await ValidateProviderSelectionAsync(
            request, providerRegistry, providerAdapters, providerPlugins,
            identity.User.Id, cancellationToken);
        if (providerValidation.Error is not null) return providerValidation.Error;

        var observedAccount = await ReadAccountContextAsync(
            configuration, identity.User.Id, request.AccountId, cancellationToken);
        if (observedAccount is null) return ApiErrors.NotFound("channel account");
        if (!observedAccount.Enabled || !observedAccount.AuthenticationState.IsReady())
            return Conflict("The channel account is not enabled and authenticated.");
        if (!adapters.TryGetDescriptor(observedAccount.Type, out var descriptor))
            return Conflict("The channel adapter for this account is not installed.");
        if (!TryValidateAdapterAddress(adapters, descriptor, input!, out input, out error))
            return Invalid(error!);
        var discovered = await ResolveBindingTopologyAsync(
            adapters, descriptor, observedAccount.Context, input!, cancellationToken);
        if (discovered.Error is not null) return discovered.Error;
        input = discovered.Input;
        if (!SupportsBinding(descriptor, input!))
            return Invalid(input!.ChannelMode == "voice"
                ? "This channel adapter does not support voice channels."
                : "This channel adapter does not support inbound text for that conversation kind.");

        // Leaving a voice session waits on the channel bridge, which no transaction may span (spec 8.3).
        // A pass that would leave one validates everything, rolls back and asks for it; the session is
        // left with no locks held; a second pass validates everything again under its locks, starting
        // with the request's expected revision, and commits. A change in between is a conflict.
        VoiceSessionToLeave? toLeave = null;
        var refused = await ApplyBindingUpdateAsync(bindingId, request, configuration, identity, adapters,
            observedAccount, descriptor, input!, providerValidation, voiceLeft: false, leave => toLeave = leave, cancellationToken);
        if (refused is not null) return refused;
        if (toLeave is { } session)
        {
            if (await LeaveVoiceSessionIfCurrentAsync(session, cancellationToken) is { } failure) return failure;
            refused = await ApplyBindingUpdateAsync(bindingId, request, configuration, identity, adapters,
                observedAccount, descriptor, input!, providerValidation, voiceLeft: true, _ => { }, cancellationToken);
            if (refused is not null) return refused;
        }

        // A route this changed has a new generation; what the earlier one left unsent never goes out.
        await lifecycle.SettleOwnerAsync(identity.User.Id, cancellationToken);
        var updated = await ReadBindingsAsync(
            configuration, identity.User.Id, bindingId, cancellationToken);
        return Results.Ok((await WithNodesAsync(identity.User.Id, updated, nodes, cancellationToken)).Single());
    }

    // A voice session this update or deletion must leave first: the binding's channel when it was read.
    private sealed record VoiceSessionToLeave(IChannelVoiceControlCapability Voice, ChannelAccountContext Account,
        string? ScopeId, string ConversationId);

    // Waits on the channel bridge: callers hold no transaction. Null when the binding may go on. The adapter leaves only while
    // the bot is in exactly this binding's room (a voice room always has a server); anywhere else it is left alone.
    private static async Task<IResult?> LeaveVoiceSessionIfCurrentAsync(VoiceSessionToLeave target, CancellationToken cancellationToken)
    {
        if (target.ScopeId is null) return null;
        try
        {
            ChannelVoiceContract.Validate((await target.Voice.LeaveVoiceAsync(
                target.Account, new(target.ScopeId, target.ConversationId), cancellationToken)).Session);
            return null;
        }
        catch (Exception exception) when (
            exception is ChannelAuthenticationUnavailableException
                or ChannelProtocolException
            || exception is OperationCanceledException
                && !cancellationToken.IsCancellationRequested)
        {
            return Results.Json(new
            {
                error = "The active voice session could not be left; the binding was preserved."
            }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    // One update attempt in one transaction. Null when it committed or asked for a voice session to be
    // left (rolled back; UpdateBindingAsync); otherwise the refusal.
    private static async Task<IResult?> ApplyBindingUpdateAsync(
        Guid bindingId,
        SaveChannelBindingRequest request,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        ChannelAccountRecord observedAccount,
        ChannelPluginDescriptor descriptor,
        NormalizedBinding input,
        ProviderSelectionValidationResult providerValidation,
        bool voiceLeft,
        Action<VoiceSessionToLeave> leaveVoice,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await BeginOwnerAsync(configuration, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Native fact writers and routing use account→binding ordering. Pin the
        // same account before the binding row, including permission recovery.
        if (!await LockBindingOwnerAsync(connection, transaction, identity.User.Id, cancellationToken))
            return ApiErrors.NotFound("channel binding");
        await using (var accountFence = new NpgsqlCommand(
            "SELECT id FROM channel_accounts WHERE id=@account AND retired_at IS NULL FOR UPDATE", connection, transaction))
        {
            accountFence.Parameters.AddWithValue("account", request.AccountId);
            if (await accountFence.ExecuteScalarAsync(cancellationToken) is null) return ApiErrors.NotFound("channel account");
        }
        const string lockSql = """
            SELECT b.account_id, b.agent_id, b.conversation_id, b.revision,
                   a.type, a.enabled, a.authentication_state,
                   b.conversation_kind, b.native_scope_id,
                   b.native_conversation_id, b.native_thread_id, b.routing_mode,
                   b.channel_mode, a.configuration::text, a.revision, b.project_id, a.state_namespace,
                   b.voice_stop_phrases
            FROM channel_bindings b
            INNER JOIN channel_accounts a
                ON a.id = b.account_id
            WHERE b.id = @id AND b.owner_user_id = @owner_user_id
            FOR UPDATE OF b, a;
            """;
        Guid currentAgentId;
        Guid currentConversationId;
        string accountType;
        string currentConversationKind;
        string? currentScopeId;
        string currentNativeConversationId;
        string? currentThreadId;
        string currentRoutingMode;
        string currentChannelMode;
        Guid? currentProjectId;
        string[]? currentStopPhrases;
        ChannelAccountContext currentAccount;
        await using (var command = new NpgsqlCommand(lockSql, connection, transaction))
        {
            command.Parameters.AddWithValue("id", bindingId);
            command.Parameters.AddWithValue("owner_user_id", identity.User.Id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("channel binding");
            if (reader.GetGuid(0) != request.AccountId)
                return Invalid("A binding cannot move to a different channel account.");
            currentAgentId = reader.GetGuid(1);
            currentConversationId = reader.GetGuid(2);
            if (reader.GetInt64(3) != request.ExpectedRevision)
                return Conflict("Channel binding changed since it was loaded. Refresh and try again.");
            accountType = reader.GetString(4);
            if (!reader.GetBoolean(5)
                || !ChannelAuthenticationStates.Parse(reader.GetString(6)).IsReady())
                return Conflict("The channel account is not enabled and authenticated.");
            currentConversationKind = reader.GetString(7);
            currentScopeId = reader.IsDBNull(8) ? null : reader.GetString(8);
            currentNativeConversationId = reader.GetString(9);
            currentThreadId = reader.IsDBNull(10) ? null : reader.GetString(10);
            currentRoutingMode = reader.GetString(11);
            currentChannelMode = reader.GetString(12);
            currentAccount = new(
                request.AccountId, reader.GetGuid(16), accountType,
                ChannelConfiguration.Parse(reader.GetString(13)));
            if (reader.GetInt64(14) != observedAccount.Revision)
                return Conflict("Channel account changed while the channel was being inspected. Refresh and try again.");
            currentProjectId = reader.IsDBNull(15) ? null : reader.GetGuid(15);
            currentStopPhrases = reader.IsDBNull(17) ? null : reader.GetFieldValue<string[]>(17);
        }
        if (await AgentNameAsync(
                connection, transaction, identity.User.Id, request.AgentId, cancellationToken) is not { } agentName)
            return ApiErrors.NotFound("agent");
        // A kept list is checked again against a new agent's name.
        if (StopPhraseNamingAgent(request.VoiceStopPhrases
                ?? (currentAgentId != request.AgentId && input.ChannelMode == "voice" ? currentStopPhrases : null), agentName)
            is { } stopPhraseError) return stopPhraseError;
        var project = input.ProjectId is { } projectId
            ? await LockBindingProjectAsync(connection, transaction, identity.User.Id, projectId, cancellationToken)
            : null;
        if (ProjectError(input, project) is { } projectError) return projectError;
        // Every owner's bindings count, and this owner can see only its own, so the question goes to the
        // routing projection. The unique indexes decide a race; both answers are the same words.
        var occupant = await ChannelRouteAdmission.ReadExactOccupantAsync(connection, transaction, request.AccountId, input.Address, cancellationToken);
        if (occupant is { } other && other != bindingId) return AddressOccupied();

        var nativeTargetChanged = currentConversationKind != input.ConversationKind
            || currentScopeId != input.Address.ScopeId
            || currentNativeConversationId != input.Address.ConversationId
            || currentThreadId != input.Address.ThreadId
            || currentRoutingMode != input.RoutingMode
            || currentChannelMode != input.ChannelMode;
        // A coding binding's conversations belong to its project: changing the project (or
        // making a single route's current non-coding conversation canonical for a project)
        // starts a fresh conversation, and forum children are re-created on next use. The
        // previous conversations keep their branches.
        var projectChanged = currentProjectId != input.ProjectId;
        var replacesConversation = currentAgentId != request.AgentId || projectChanged
            || input.ProjectId is { } boundProject && input.RoutingMode == "single"
            && !await IsCodingConversationOfAsync(connection, transaction, currentConversationId, boundProject,
                cancellationToken);
        var resetsSubconversations = currentAgentId != request.AgentId || projectChanged || nativeTargetChanged;
        if (resetsSubconversations && await HasOwnedInboundPreparationAsync(connection, transaction,
            identity.User.Id, bindingId, cancellationToken))
            return Conflict("Cannot change this route while an authorized inbound message is preparing or owns staged attachments.");
        if (resetsSubconversations
            && await HasActiveSubconversationWorkAsync(
                connection, transaction, identity.User.Id, bindingId,
                cancellationToken))
            return Conflict(
                "Cannot change this route while one of its sub-conversations has queued or running work.");

        var conversationId = currentConversationId;
        if (replacesConversation)
        {
            if (!await ChannelConversationControl.LockConversationAsync(
                    connection, transaction, identity.User.Id,
                    currentConversationId, cancellationToken))
                return ApiErrors.NotFound("conversation");
            if (await ChannelConversationControl.HasActiveWorkAsync(
                    connection, transaction, identity.User.Id,
                    currentConversationId, cancellationToken))
                return Conflict(currentAgentId != request.AgentId
                    ? "Cannot reassign a channel binding while its conversation has queued or running work."
                    : "Cannot start this binding's new conversation (project or route change) while its conversation has queued or running work.");
            conversationId = Guid.NewGuid();
            var inserted = providerValidation.Selection is null
                ? await ChannelConversationControl.TryCloneConversationAsync(
                    connection, transaction, identity.User.Id, request.AgentId,
                    currentConversationId, conversationId,
                    ChannelConversationControl.ConversationTitle(
                        input.DisplayName, conversationId), cancellationToken)
                : await InsertConversationAsync(
                    connection, transaction, identity.User.Id, request.AgentId,
                    conversationId, input.DisplayName, providerValidation.Selection,
                    cancellationToken);
            if (!inserted)
                return providerValidation.Selection is null
                    ? ProviderUnavailable()
                    : ProviderSelectionConflict();
            await MakeCanonicalCodingConversationAsync(connection, transaction, identity.User.Id,
                request.AgentId, input, conversationId, cancellationToken);
        }
        else if (providerValidation.Selection is not null)
        {
            var currentSelection = await LockConversationProviderSelectionAsync(
                connection, transaction, identity.User.Id, currentConversationId,
                cancellationToken);
            if (currentSelection is null) return ApiErrors.NotFound("conversation");
            if (!currentSelection.Matches(providerValidation.Selection))
            {
                if (await ChannelConversationControl.HasActiveWorkAsync(
                        connection, transaction, identity.User.Id,
                        currentConversationId, cancellationToken))
                    return Conflict(
                        "Cannot change a channel conversation's provider selection while it has queued or running work.");
                if (!await TryUpdateConversationProviderSelectionAsync(
                        connection, transaction, identity.User.Id,
                        currentConversationId, providerValidation.Selection,
                        cancellationToken))
                    return ProviderSelectionConflict();
            }
        }

        var leavesCurrentVoice = currentChannelMode == "voice"
            && (!input.Enabled || input.ChannelMode != "voice"
                || currentScopeId != input.Address.ScopeId
                || currentNativeConversationId != input.Address.ConversationId);
        if (leavesCurrentVoice && !voiceLeft)
        {
            if (!adapters.TryResolveCapability<IChannelVoiceControlCapability>(
                    accountType, out var voice))
                return Conflict("The channel adapter does not provide voice control.");
            leaveVoice(new(voice!, currentAccount, currentScopeId, currentNativeConversationId));
            return null;
        }

        // Asking for active memory on a binding that cannot have it is refused with the reason, as on creation: the
        // request's own fields decide where it sends them, the stored ones where it omits them. (The UPDATE below
        // still forces it off when another field of a later request removes the eligibility.)
        if (input.ActiveMemory is true)
        {
            await using var eligibility = new NpgsqlCommand(
                "SELECT multi_user, allow_memory_lookups, disabled_tools FROM channel_bindings WHERE id=@id AND owner_user_id=@owner",
                connection, transaction);
            eligibility.Parameters.AddWithValue("id", bindingId);
            eligibility.Parameters.AddWithValue("owner", identity.User.Id);
            bool storedMultiUser, storedLookups;
            string[] storedDisabledTools;
            await using (var reader = await eligibility.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("channel binding");
                (storedMultiUser, storedLookups, storedDisabledTools) = (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetFieldValue<string[]>(2));
            }
            var multiUser = input.ConversationKind == "group" && (input.MultiUser ?? storedMultiUser);
            var lookups = multiUser && (input.AllowMemoryLookups ?? storedLookups);
            if (!ActiveMemorySettings.Available(multiUser, lookups, input.DisabledTools ?? storedDisabledTools))
                return Invalid(multiUser && !lookups
                    ? "Active memory is unavailable on a multi-user binding unless it allows memory lookups."
                    : "Active memory is unavailable while the binding's memory_search tool is switched off.");
        }

        const string updateSql = """
            UPDATE channel_bindings
            SET agent_id = @agent_id,
                conversation_id = @conversation_id,
                display_name = @display_name,
                conversation_kind = @conversation_kind,
                native_scope_id = @native_scope_id,
                native_conversation_id = @native_conversation_id,
                native_thread_id = @native_thread_id,
                routing_mode = @routing_mode,
                channel_mode = @channel_mode,
                require_agent_name = CASE WHEN @conversation_kind = 'group'
                    THEN COALESCE(@require_agent_name, require_agent_name)
                    ELSE FALSE END,
                multi_user = CASE WHEN @conversation_kind = 'group'
                    THEN COALESCE(@multi_user, multi_user)
                    ELSE FALSE END,
                node_id = CASE WHEN @node_set THEN @node_id ELSE node_id END,
                node_restricted = COALESCE(@node_restricted, node_restricted),
                disabled_tools = COALESCE(@disabled_tools, disabled_tools),
                -- Forced off on a binding that is (or becomes) multi-user without memory lookups allowed, or loses memory_search.
                active_memory = CASE
                    WHEN ((CASE WHEN @conversation_kind = 'group' THEN COALESCE(@multi_user, multi_user) ELSE FALSE END)
                            AND NOT COALESCE(@allow_memory_lookups, allow_memory_lookups))
                        OR 'memory_search' = ANY (COALESCE(@disabled_tools, disabled_tools)) THEN FALSE
                    -- Losing the opt-in (disallowed, or no longer multi-user) clears it unless this request sets it anew.
                    WHEN allow_memory_lookups AND NOT ((CASE WHEN @conversation_kind = 'group'
                            THEN COALESCE(@multi_user, multi_user) ELSE FALSE END) AND COALESCE(@allow_memory_lookups, allow_memory_lookups))
                        THEN COALESCE(@active_memory, FALSE)
                    ELSE COALESCE(@active_memory, active_memory) END,
                active_memory_summarize = CASE WHEN @active_memory_summarize_set THEN @active_memory_summarize
                    ELSE active_memory_summarize END,
                -- Only a multi-user binding has it; one that stops being multi-user loses it.
                allow_memory_lookups = (CASE WHEN @conversation_kind = 'group' THEN COALESCE(@multi_user, multi_user) ELSE FALSE END)
                    AND COALESCE(@allow_memory_lookups, allow_memory_lookups),
                -- Likewise the Audience threshold; omitted keeps it.
                audience_threshold = CASE WHEN (CASE WHEN @conversation_kind = 'group' THEN COALESCE(@multi_user, multi_user) ELSE FALSE END)
                    THEN CASE WHEN @audience_threshold_set THEN @audience_threshold ELSE audience_threshold END END,
                -- Omitted: kept on a voice binding, on for a binding that becomes voice.
                voice_coalescing = CASE WHEN @channel_mode = 'voice'
                    THEN COALESCE(@voice_coalescing,
                        CASE WHEN channel_mode = 'voice' THEN voice_coalescing ELSE TRUE END)
                    ELSE FALSE END,
                -- Omitted: kept on a voice binding (null, the default list, for one that becomes voice); none on text.
                voice_stop_phrases = CASE WHEN @channel_mode = 'voice'
                    THEN CASE WHEN @voice_stop_phrases_set THEN @voice_stop_phrases ELSE voice_stop_phrases END END,
                show_thinking = COALESCE(@show_thinking, show_thinking),
                show_token_usage = COALESCE(@show_token_usage, show_token_usage),
                -- The save's own lookup names the channel; without one, a name is kept only while the channel stays the same.
                native_conversation_name = CASE WHEN @native_conversation_name IS NOT NULL THEN @native_conversation_name
                    WHEN native_scope_id IS NOT DISTINCT FROM @native_scope_id AND native_conversation_id = @native_conversation_id
                        THEN native_conversation_name END,
                native_conversation_name_observed_at = CASE WHEN @native_conversation_name IS NOT NULL THEN clock_timestamp()
                    WHEN native_scope_id IS NOT DISTINCT FROM @native_scope_id AND native_conversation_id = @native_conversation_id
                        THEN native_conversation_name_observed_at END,
                native_conversation_name_miss = NULL,
                native_conversation_name_missed_at = NULL,
                project_id = @project_id,
                attach_diff = @project_id IS NOT NULL AND COALESCE(@attach_diff, attach_diff),
                enabled = @enabled,
                -- The owner's explicit choice ends a suspension; nothing else may (spec 10.3).
                suspended_reason = CASE WHEN @enabled THEN NULL ELSE suspended_reason END,
                revision = revision + 1,
                updated_at = clock_timestamp()
            WHERE id = @id AND owner_user_id = @owner_user_id;
            """;
        try
        {
            await using (var command = new NpgsqlCommand(updateSql, connection, transaction))
            {
                AddBindingParameters(command, identity.User.Id, bindingId,
                    request.AgentId, conversationId, input);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            if (conversationId == currentConversationId)
            {
                await using var renameConversation = new NpgsqlCommand("""
                    UPDATE conversations
                    SET title = @title
                    WHERE id = @id AND owner_user_id = @owner_user_id
                      AND agent_id = @agent_id;
                    """, connection, transaction);
                renameConversation.Parameters.AddWithValue("id", conversationId);
                renameConversation.Parameters.AddWithValue(
                    "owner_user_id", identity.User.Id);
                renameConversation.Parameters.AddWithValue("agent_id", request.AgentId);
                renameConversation.Parameters.AddWithValue(
                    "title", ChannelConversationControl.ConversationTitle(
                        input.DisplayName, conversationId));
                await renameConversation.ExecuteNonQueryAsync(cancellationToken);
            }
            if (resetsSubconversations)
            {
                await using var clearChildren = new NpgsqlCommand("""
                    DELETE FROM channel_binding_subconversations
                    WHERE binding_id=@binding_id AND owner_user_id=@owner_user_id;
                    """, connection, transaction);
                clearChildren.Parameters.AddWithValue("binding_id", bindingId);
                clearChildren.Parameters.AddWithValue("owner_user_id", identity.User.Id);
                await clearChildren.ExecuteNonQueryAsync(cancellationToken);
            }
            await ChannelNativeAvailability.ResetForBindingMutationAsync(connection, transaction,
                identity.User.Id, bindingId, nativeTargetChanged,
                descriptor.BindingPresentation?.DiscoverTopology == true, cancellationToken);
            await ReplaceAllowedUsersAsync(
                connection, transaction, identity.User.Id, bindingId,
                input.AllowedUsers, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return AddressOccupied();
        }
        return null;
    }

    private static async Task<IResult> StartFreshConversationAsync(
        Guid bindingId,
        StartFreshConversationManagementRequest request,
        CurrentIdentity identity,
        IChannelConversationControl conversationControl,
        CancellationToken cancellationToken)
    {
        ChannelConversationRotationOutcome outcome;
        try
        {
            outcome = await conversationControl.StartFreshFromManagementAsync(
                identity.User.Id, bindingId, request.ExpectedRevision,
                request.RequestId!, cancellationToken);
        }
        catch (ChannelManagementValidationException exception)
        {
            return Invalid(exception.Message);
        }

        return outcome.Status switch
        {
            ChannelConversationRotationStatus.Started => Results.Ok(
                RotationResponse(outcome.Rotation!, replayed: false)),
            ChannelConversationRotationStatus.Replayed => Results.Ok(
                RotationResponse(outcome.Rotation!, replayed: true)),
            ChannelConversationRotationStatus.DeniedOrNotFound => ApiErrors.NotFound("channel binding"),
            ChannelConversationRotationStatus.RevisionConflict => Conflict(
                "Channel binding changed since it was loaded. Refresh and try again."),
            ChannelConversationRotationStatus.RequestConflict => Conflict(
                "That channel conversation request ID was already used for a different request."),
            ChannelConversationRotationStatus.SubconversationRequired => Conflict(
                "Sub-conversations are rotated individually. Use the channel's new-conversation command inside one sub-conversation."),
            ChannelConversationRotationStatus.Busy => Conflict(
                "Cannot start a fresh channel conversation while the current conversation has queued or running work."),
            ChannelConversationRotationStatus.ProviderUnavailable => ProviderUnavailable(),
            _ => throw new InvalidOperationException(
                "Unknown channel conversation rotation outcome.")
        };
    }

    private static Task<IResult> ReadVoiceSessionAsync(
        Guid bindingId,
        HttpContext httpContext,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        return ControlVoiceSessionAsync(
            bindingId, "read", configuration, identity, adapters, cancellationToken);
    }

    private static Task<IResult> JoinVoiceSessionAsync(
        Guid bindingId,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        CancellationToken cancellationToken) =>
        ControlVoiceSessionAsync(
            bindingId, "join", configuration, identity, adapters, cancellationToken);

    private static async Task<IResult> ReadVoiceContextAsync(
        Guid bindingId,
        HttpContext httpContext,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelVoiceContextStore contexts,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        var binding = await ReadVoiceBindingAsync(
            configuration, identity.User.Id, bindingId, cancellationToken);
        if (binding is null) return ApiErrors.NotFound("channel binding");
        if (binding.ChannelMode != "voice")
            return Invalid("This binding is not a voice channel.");
        if (binding.Account.Type != CloakChannelAdapter.Type)
            return Invalid("Live voice context is available only for Cloak bindings.");
        if (!binding.BindingEnabled || !binding.AccountEnabled
            || !binding.AuthenticationState.IsReady() || !binding.NativeAvailable)
            return Conflict(
                "Live voice context requires an enabled, available voice binding and an authenticated account.");

        return Results.Ok(new
        {
            context = contexts.Read(binding.Account,
                new(binding.ScopeId!, binding.ConversationId), binding.Route)
        });
    }

    private static Task<IResult> LeaveVoiceSessionAsync(
        Guid bindingId,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        CancellationToken cancellationToken) =>
        ControlVoiceSessionAsync(
            bindingId, "leave", configuration, identity, adapters, cancellationToken);

    private static async Task<IResult> ControlVoiceSessionAsync(
        Guid bindingId,
        string operation,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        CancellationToken cancellationToken)
    {
        var binding = await ReadVoiceBindingAsync(
            configuration, identity.User.Id, bindingId, cancellationToken);
        if (binding is null) return ApiErrors.NotFound("channel binding");
        if (binding.ChannelMode != "voice")
            return Invalid("This binding is not a voice channel.");
        if (!adapters.TryResolveCapability<IChannelVoiceControlCapability>(
                binding.Account.Type, out var capability))
            return Conflict("The channel adapter does not provide voice control.");
        if (operation == "join"
            && (!binding.BindingEnabled || !binding.AccountEnabled
                || !binding.AuthenticationState.IsReady() || !binding.NativeAvailable))
            return Conflict(
                "Enable the available voice binding and its authenticated channel account before joining.");
        try
        {
            // The connection has one bot and one voice session, shared by every Administrator's bindings. A binding acts on
            // and reports only its own room: another Administrator's room is reported as only that (no address, roster or
            // count), and leave refuses it. Join is how a binding directs the bot, so it may move it from there.
            if (operation == "leave")
            {
                // The adapter checks the room and leaves as one step; when the bot was elsewhere nothing changed, and the
                // session it reports says where, to answer as a read would.
                var leave = await capability!.LeaveVoiceAsync(
                    binding.Account, new(binding.ScopeId!, binding.ConversationId), cancellationToken);
                var after = ChannelVoiceContract.Validate(leave.Session);
                var afterRoom = await LocateVoiceRoomAsync(configuration, identity.User.Id, binding, after, cancellationToken);
                return !leave.Left && afterRoom == VoiceRoom.OtherAdministrator
                    ? Conflict(OtherAdministratorVoiceRoom)
                    : Results.Ok(BindingVoiceSession.For(after, afterRoom));
            }
            var current = ChannelVoiceContract.Validate(
                await capability!.ReadVoiceSessionAsync(binding.Account, cancellationToken));
            var room = await LocateVoiceRoomAsync(configuration, identity.User.Id, binding, current, cancellationToken);
            switch (operation)
            {
                case "read":
                    return Results.Ok(BindingVoiceSession.For(current, room));
                case "join":
                    var joined = ChannelVoiceContract.Validate(await capability.JoinVoiceAsync(
                        binding.Account, new(binding.ScopeId!, binding.ConversationId), cancellationToken));
                    var joinedRoom = await LocateVoiceRoomAsync(configuration, identity.User.Id, binding, joined, cancellationToken);
                    return Results.Ok(BindingVoiceSession.For(joined, joinedRoom) with
                    {
                        MovedFromAnotherAdministrator = room == VoiceRoom.OtherAdministrator
                    });
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
        }
        catch (Exception exception) when (
            exception is ChannelAuthenticationUnavailableException
                or ChannelProtocolException
                or ChannelManagementValidationException
            || exception is OperationCanceledException
                && !cancellationToken.IsCancellationRequested)
        {
            return Results.Json(new { error = exception.Message },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private const string OtherAdministratorVoiceRoom =
        "The bot is in use in another Administrator's voice room. Leave acts only on this binding's room; nothing was changed.";

    private enum VoiceRoom { None, Own, OtherAdministrator }

    // Where the session is, seen from this binding: its own room, a room another Administrator bound, or neither (no room, an
    // unbound room, or another of the caller's rooms). An address has at most one route (channel_routes_address_idx), and
    // routes are read without an owner (spec 10.2); only the holder's identity is compared, nothing of it is returned.
    private static async Task<VoiceRoom> LocateVoiceRoomAsync(IConfiguration configuration, Guid ownerUserId,
        VoiceBindingControl binding, ChannelVoiceSession session, CancellationToken cancellationToken)
    {
        if (session.Status != "connected") return VoiceRoom.None;
        if (session.ScopeId == binding.ScopeId && session.ConversationId == binding.ConversationId) return VoiceRoom.Own;
        await using var connection = await SystemDb.OpenAsync(ConnectionString(configuration), cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM channel_routes
                WHERE account_id=@account AND native_scope_id=@scope AND native_conversation_id=@conversation
                  AND native_thread_id IS NULL AND owner_user_id<>@owner);
            """, connection);
        command.Parameters.AddWithValue("account", binding.Account.Id);
        command.Parameters.AddWithValue("scope", session.ScopeId!);
        command.Parameters.AddWithValue("conversation", session.ConversationId!);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))! ? VoiceRoom.OtherAdministrator : VoiceRoom.None;
    }

    // A binding's view of the shared voice session: the session itself only in the binding's own room. Status
    // "otherAdministrator" says only that the bot is in another Administrator's room; "disconnected" that it is not in this
    // room. MovedFromAnotherAdministrator is set by a join that took the bot out of another Administrator's room.
    private sealed record BindingVoiceSession(
        string Status,
        string? ScopeId,
        string? ConversationId,
        DateTime? JoinedAt,
        IReadOnlyList<ChannelVoiceParticipant> Participants,
        bool MediaReady,
        string MediaState,
        bool CanListen,
        bool CanSpeak,
        bool MovedFromAnotherAdministrator = false)
    {
        private static readonly BindingVoiceSession NotInThisRoom = Absent("disconnected");

        internal static BindingVoiceSession For(ChannelVoiceSession session, VoiceRoom room) => room switch
        {
            VoiceRoom.Own => new(session.Status, session.ScopeId, session.ConversationId, session.JoinedAt,
                session.Participants!, session.MediaReady, session.MediaState, session.CanListen, session.CanSpeak),
            VoiceRoom.OtherAdministrator => Absent("otherAdministrator"),
            _ => NotInThisRoom
        };

        private static BindingVoiceSession Absent(string status) =>
            new(status, null, null, null, [], false, "disconnected", false, false);
    }

    private static async Task<VoiceBindingControl?> ReadVoiceBindingAsync(
        IConfiguration configuration,
        Guid ownerUserId,
        Guid bindingId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerScopeAsync(configuration, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT a.id, a.state_namespace, a.type, a.configuration::text,
                   a.enabled, a.authentication_state, b.enabled, b.native_available,
                   b.channel_mode,
                   b.native_scope_id, b.native_conversation_id, b.route_generation
            FROM channel_bindings b
            INNER JOIN channel_accounts a
              ON a.id=b.account_id
            WHERE b.id=@binding_id AND b.owner_user_id=@owner_user_id;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("binding_id", bindingId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var account = new ChannelAccountContext(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
            ChannelConfiguration.Parse(reader.GetString(3)));
        return new(account, reader.GetBoolean(4),
            ChannelAuthenticationStates.Parse(reader.GetString(5)), reader.GetBoolean(6),
            reader.GetBoolean(7), reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetString(10),
            new(bindingId, reader.GetInt64(11)));
    }

    private static async Task<IResult> DeleteBindingAsync(
        Guid bindingId,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelAdapterCatalog adapters,
        ChannelRouteLifecycle lifecycle,
        CancellationToken cancellationToken)
    {
        // Claim, work, revalidate: the session is left with no locks held (spec 8.3), and the deletion
        // goes on only while the binding still names the channel that was left.
        var binding = await ReadVoiceBindingAsync(configuration, identity.User.Id, bindingId, cancellationToken);
        if (binding is null) return ApiErrors.NotFound("channel binding");
        if (binding.ChannelMode == "voice"
            && adapters.TryResolveCapability<IChannelVoiceControlCapability>(
                binding.Account.Type, out var voice)
            && await LeaveVoiceSessionIfCurrentAsync(
                new(voice!, binding.Account, binding.ScopeId, binding.ConversationId), cancellationToken) is { } failure)
            return failure;

        await using var ownerDb = await BeginOwnerAsync(configuration, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var read = new NpgsqlCommand("""
            SELECT b.channel_mode, b.native_scope_id, b.native_conversation_id
            FROM channel_bindings b
            INNER JOIN channel_accounts a
              ON a.id=b.account_id
            WHERE b.id=@binding_id AND b.owner_user_id=@owner_user_id
            FOR UPDATE OF b, a;
            """, connection, transaction))
        {
            read.Parameters.AddWithValue("binding_id", bindingId);
            read.Parameters.AddWithValue("owner_user_id", identity.User.Id);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ApiErrors.NotFound("channel binding");
            if (reader.GetString(0) != binding.ChannelMode
                || (reader.IsDBNull(1) ? null : reader.GetString(1)) != binding.ScopeId
                || reader.GetString(2) != binding.ConversationId)
                return Conflict("Channel binding changed while it was being deleted. Refresh and try again.");
        }
        await using var command = new NpgsqlCommand("""
            DELETE FROM channel_bindings
            WHERE id = @id AND owner_user_id = @owner_user_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", bindingId);
        command.Parameters.AddWithValue("owner_user_id", identity.User.Id);
        if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
            return ApiErrors.NotFound("channel binding");
        await transaction.CommitAsync(cancellationToken);
        await lifecycle.SettleOwnerAsync(identity.User.Id, cancellationToken);
        return Results.NoContent();
    }

    private static bool TryNormalizeBinding(
        SaveChannelBindingRequest request,
        out NormalizedBinding? input,
        out string? error)
    {
        input = null;
        try
        {
            var displayName = ChannelManagementValidation.ValidateRequiredText(
                request.DisplayName, "Display name",
                ChannelManagementValidation.MaxBindingDisplayNameLength);
            var kind = request.ConversationKind switch
            {
                "direct" => "direct",
                "group" => "group",
                _ => throw new ChannelManagementValidationException(
                    "Conversation kind must be 'direct' or 'group'.")
            };
            var routingMode = request.RoutingMode switch
            {
                null or "single" => "single",
                "subconversation" => "subconversation",
                _ => throw new ChannelManagementValidationException(
                    "Routing mode must be 'single' or 'subconversation'.")
            };
            var channelMode = request.ChannelMode switch
            {
                null or "text" => "text",
                "voice" => "voice",
                _ => throw new ChannelManagementValidationException(
                    "Channel mode must be 'text' or 'voice'.")
            };
            var address = ChannelManagementValidation.ValidateNativeAddress(new(
                request.NativeScopeId, request.NativeConversationId!, request.NativeThreadId));
            if (routingMode == "subconversation"
                && (kind != "group" || address.ThreadId is not null))
                throw new ChannelManagementValidationException(
                    "Sub-conversation routing requires a group container without a fixed thread ID.");
            if (channelMode == "voice"
                && (kind != "group" || routingMode != "single"
                    || address.ScopeId is null || address.ThreadId is not null))
                throw new ChannelManagementValidationException(
                    "Voice channels require one group channel with a scope ID and no thread ID.");
            if (request.ProjectId == Guid.Empty)
                throw new ChannelManagementValidationException(
                    "Project ID must be a project's ID, or null for a binding without a project.");
            if (request.AttachDiff is true && request.ProjectId is null)
                throw new ChannelManagementValidationException(
                    "Attaching diffs is available only for bindings with a project.");
            if (request.MultiUser is true && kind != "group")
                throw new ChannelManagementValidationException(
                    "Multi-user channels are available only for group bindings.");
            var users = NormalizeAllowedUsers(request.AllowedUsers);
            string[]? disabledTools = null;
            if (request.DisabledTools is not null)
            {
                if (request.DisabledTools.Count > ChannelToolSwitches.MaximumDisabled)
                    throw new ChannelManagementValidationException($"At most {ChannelToolSwitches.MaximumDisabled} tools can be switched off.");
                disabledTools = ChannelToolSwitches.Normalize(request.DisabledTools, out var toolError);
                if (toolError is not null) throw new ChannelManagementValidationException(toolError);
            }
            if (!ActiveMemorySettings.TryParseApiSummarize(request.ActiveMemorySummarize, out var activeMemorySummarize))
                throw new ChannelManagementValidationException("Active memory summarize must be 'agent', 'on' or 'off'.");
            // A binding without memory_search cannot have active memory, and a multi-user one only while it allows memory
            // lookups: the request that asks for both multi-user and active memory states that opt-in (design section 2).
            if (request.ActiveMemory is true
                && !ActiveMemorySettings.Available(request.MultiUser is true, request.AllowMemoryLookups is true, disabledTools ?? []))
                throw new ChannelManagementValidationException(request.MultiUser is true
                    ? "Active memory is unavailable on a multi-user binding unless it allows memory lookups."
                    : "Active memory is unavailable while the binding's memory_search tool is switched off.");
            // Memory lookups are only ever off in a multi-user binding, so only one can allow them (MultiUserMemoryLookups).
            if (request.AllowMemoryLookups is true && (kind != "group" || request.MultiUser is false))
                throw new ChannelManagementValidationException(
                    "Memory lookups can be allowed only on a multi-user binding.");
            var stopPhrases = request.VoiceStopPhrases is null ? null
                : new StoredStopPhrases(ChannelVoiceStopWord.NormalizePhrases(request.VoiceStopPhrases));
            // An Audience threshold (ChannelAudienceAdmission): greater than 0 and at most 1, on a multi-user binding only.
            if (request.AudienceThreshold.Value is { } threshold)
            {
                if (!(threshold > 0 && threshold <= 1))
                    throw new ChannelManagementValidationException(ChannelAudienceAdmission.RangeError);
                if (kind != "group" || request.MultiUser is false)
                    throw new ChannelManagementValidationException(ChannelAudienceAdmission.MultiUserOnlyError);
            }
            input = new(
                displayName, kind, routingMode, channelMode, address, request.Enabled,
                request.ShowThinking, request.ShowTokenUsage,
                request.RequireAgentName, users, request.ProjectId, request.AttachDiff, request.MultiUser,
                request.VoiceCoalescing, request.NodeId, request.NodeRestricted, disabledTools,
                request.ActiveMemory, request.ActiveMemorySummarize is null ? null : new(activeMemorySummarize),
                request.AllowMemoryLookups, stopPhrases, AudienceThreshold: request.AudienceThreshold);
            error = null;
            return true;
        }
        catch (ChannelManagementValidationException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static bool SupportsInboundKind(
        ChannelPluginDescriptor descriptor,
        string kind) => descriptor.Supports(ChannelCapabilities.InboundText)
        && descriptor.Supports(kind == "direct"
            ? ChannelCapabilities.InboundDirectMessages
            : ChannelCapabilities.InboundGroupMessages);

    private static bool SupportsBinding(
        ChannelPluginDescriptor descriptor,
        NormalizedBinding input) => input.ChannelMode == "voice"
        ? input.ConversationKind == "group"
          && descriptor.Supports(ChannelCapabilities.VoiceControl)
        : SupportsInboundKind(descriptor, input.ConversationKind);

    private static bool TryValidateAdapterAddress(
        ChannelAdapterCatalog adapters,
        ChannelPluginDescriptor descriptor,
        NormalizedBinding input,
        out NormalizedBinding normalized,
        out string? error)
    {
        normalized = input;
        if (input.ChannelMode == "text" && input.Address.ThreadId is not null
            && !descriptor.Supports(ChannelCapabilities.InboundThreads))
        {
            error = "This channel adapter does not support inbound threads.";
            return false;
        }
        if (input.ChannelMode == "text" && input.RoutingMode == "subconversation"
            && (!descriptor.Supports(ChannelCapabilities.InboundThreads)
                || descriptor.BindingPresentation?.Group?.Subconversations is null))
        {
            error = "This channel adapter does not support one-conversation-per-sub-conversation routing.";
            return false;
        }
        try
        {
            if (adapters.TryResolveCapability<IChannelBindingValidationCapability>(
                    descriptor.Type, out var validator))
                normalized = input with
                {
                    Address = validator!.ValidateBindingAddress(
                        input.ConversationKind, input.Address)
                };
            error = null;
            return true;
        }
        catch (ChannelManagementValidationException exception)
        {
            error = exception.Message;
            return false;
        }
    }

    private static async Task<(NormalizedBinding Input, IResult? Error)>
        ResolveBindingTopologyAsync(
            ChannelAdapterCatalog adapters,
            ChannelPluginDescriptor descriptor,
            ChannelAccountContext account,
            NormalizedBinding input,
            CancellationToken cancellationToken)
    {
        if (!adapters.TryResolveCapability<IChannelBindingDiscoveryCapability>(
                descriptor.Type, out var discovery))
            return ValidateResolvedBindingOptions(input);
        try
        {
            var topology = await discovery!.ResolveBindingTopologyAsync(
                account, input.ConversationKind, input.Address, cancellationToken);
            if (topology.RoutingMode is not ("single" or "subconversation")
                || topology.ChannelMode is not ("text" or "voice"))
                throw new ChannelProtocolException(
                    "Channel adapter returned an invalid binding topology.");
            var resolved = input with
            {
                RoutingMode = topology.RoutingMode,
                ChannelMode = topology.ChannelMode,
                ConversationName = ChannelBindingNames.Visible(topology.ConversationName)
            };
            if (resolved.RoutingMode == "subconversation"
                && (resolved.ConversationKind != "group"
                    || resolved.Address.ThreadId is not null)
                || resolved.ChannelMode == "voice"
                    && (resolved.ConversationKind != "group"
                        || resolved.RoutingMode != "single"
                        || resolved.Address.ScopeId is null
                        || resolved.Address.ThreadId is not null))
                throw new ChannelProtocolException(
                    "Channel adapter returned inconsistent binding topology.");
            return ValidateResolvedBindingOptions(resolved);
        }
        catch (ChannelManagementValidationException exception)
        {
            return (input, Invalid(exception.Message));
        }
        catch (Exception exception) when (
            AuthenticationUnavailable(exception, cancellationToken))
        {
            return (input, Results.Json(
                new { error = "Channel metadata is temporarily unavailable." },
                statusCode: StatusCodes.Status503ServiceUnavailable));
        }
    }

    private static (NormalizedBinding Input, IResult? Error) ValidateResolvedBindingOptions(
        NormalizedBinding input) =>
        (input, input.RequireAgentName is true && input.ConversationKind != "group"
            ? Invalid("Responding only when the agent is addressed is available only for server channels.")
            : input.VoiceCoalescing is true && input.ChannelMode != "voice"
            ? Invalid("Combining rapid voice messages is available only for voice channels.")
            : input.VoiceStopPhrases is not null && input.ChannelMode != "voice"
            ? Invalid("Voice stop words are available only for voice channels.")
            : input.ProjectId is not null && input.ChannelMode != "text"
                ? Invalid("A project can be bound only to a text channel or forum.")
                : null);

    // A stop word that holds the agent's name would make the name itself part of the command. Checked when a list is given
    // and when a binding keeping its list changes agent; renaming the agent itself is not rechecked, and the match stays
    // strict either way.
    private static IResult? StopPhraseNamingAgent(IReadOnlyList<string?>? entries, string agentName) =>
        entries is not null && ChannelVoiceStopWord.EntryNamingAgent(entries, agentName) is { } number
            ? Invalid(ChannelVoiceStopWord.AgentNameError(number))
            : null;

    private static async Task<string?> AgentNameAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid agentId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT name FROM agents
            WHERE id = @agent_id AND owner_user_id = @owner_user_id
            FOR KEY SHARE;
            """, connection, transaction);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<bool> LockBindingOwnerAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid owner, CancellationToken token)
    {
        // No key is changed. Preserve owner/deletion serialization while letting
        // foreign-key KEY SHARE readers complete instead of forming account→owner
        // cycles with already admitted routing/rotation transactions.
        await using var command = new NpgsqlCommand("SELECT id FROM users WHERE id=@owner FOR NO KEY UPDATE", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    private static async Task<bool> HasOwnedInboundPreparationAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid owner, Guid bindingId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM channel_bindings binding
                JOIN channel_inbound_events source ON source.owner_user_id=binding.owner_user_id
                    AND source.account_id=binding.account_id AND source.conversation_kind=binding.conversation_kind
                    AND source.native_scope_id IS NOT DISTINCT FROM binding.native_scope_id
                    AND source.native_conversation_id=binding.native_conversation_id
                    AND source.channel_mode=binding.channel_mode
                    AND (binding.routing_mode='single' AND source.native_thread_id IS NOT DISTINCT FROM binding.native_thread_id
                        OR binding.routing_mode='subconversation' AND source.native_thread_id IS NOT NULL)
                JOIN channel_allowed_users allowed ON allowed.owner_user_id=binding.owner_user_id AND allowed.binding_id=binding.id
                    AND allowed.native_user_id=source.native_user_id AND allowed.enabled
                LEFT JOIN channel_binding_subconversations child ON child.owner_user_id=binding.owner_user_id
                    AND child.binding_id=binding.id AND child.native_subconversation_id=source.native_thread_id
                    AND binding.routing_mode='subconversation'
                WHERE binding.id=@binding AND binding.owner_user_id=@owner AND (source.status='processing'
                    OR source.status='received' AND EXISTS(SELECT 1 FROM message_attachments attachment
                        WHERE attachment.owner_user_id=source.owner_user_id AND attachment.source_channel_event_id=source.id
                            AND attachment.message_id IS NULL AND attachment.agent_id=binding.agent_id
                            AND attachment.conversation_id=COALESCE(child.conversation_id,binding.conversation_id)
                            AND EXISTS(SELECT 1 FROM jsonb_array_elements(source.native_attachments) AS reference(value)
                                WHERE reference.value->>'NativeId'=attachment.native_source_attachment_id
                                    AND reference.value->>'FileName'=attachment.original_file_name))));
            """, connection, transaction);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) is true;
    }

    private static async Task<bool> HasActiveSubconversationWorkAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid bindingId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1
                FROM channel_binding_subconversations sc
                INNER JOIN runs r
                  ON r.conversation_id=sc.conversation_id
                 AND r.owner_user_id=sc.owner_user_id
                WHERE sc.owner_user_id=@owner_user_id
                  AND sc.binding_id=@binding_id
                  AND r.status IN ('queued','running')
                UNION ALL
                SELECT 1
                FROM channel_binding_subconversations sc
                INNER JOIN exec_jobs j
                  ON j.conversation_id=sc.conversation_id
                 AND j.owner_user_id=sc.owner_user_id
                WHERE sc.owner_user_id=@owner_user_id
                  AND sc.binding_id=@binding_id
                  AND (j.status IN ('queued','running')
                      OR (j.started_at IS NOT NULL AND j.process_settled_at IS NULL)));
            """, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("binding_id", bindingId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<ProviderSelectionValidationResult> ValidateProviderSelectionAsync(
        SaveChannelBindingRequest request,
        IProviderRegistryReader providerRegistry,
        ProviderAdapterCatalog providerAdapters,
        ProviderPluginDescriptorCatalog providerPlugins,
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        var selectionSupplied = request.ProviderId is not null
                                || request.Model is not null
                                || request.ReasoningEffort is not null;
        if (!selectionSupplied) return new(null, null);
        if (request.ProviderId is not Guid providerId || providerId == Guid.Empty)
            return SelectionInvalid("Provider ID is required.");
        if (string.IsNullOrWhiteSpace(request.Model)
            || request.Model.Length > ProviderConfig.MaxModelLength
            || request.Model != request.Model.Trim())
            return SelectionInvalid(
                "Model must contain 1 to 500 characters without leading or trailing whitespace.");
        if (request.ReasoningEffort is not null
            && (string.IsNullOrWhiteSpace(request.ReasoningEffort)
                || request.ReasoningEffort.Length > 100
                || request.ReasoningEffort != request.ReasoningEffort.Trim()))
            return SelectionInvalid(
                "Thinking level must be null or contain 1 to 100 characters without surrounding whitespace.");

        var provider = await providerRegistry.GetAsync(
            ownerUserId, providerId, cancellationToken);
        if (provider is null) return new(null, ApiErrors.ProviderNotFound());
        if (!provider.Enabled)
            return SelectionInvalid(
                "A disabled provider cannot be selected for a channel conversation.",
                conflict: true);
        if (!providerPlugins.TryGet(provider.Type, out var descriptor)
            || !descriptor.Supports(ProviderPurpose.Chat, provider.UseFor))
            return SelectionInvalid(
                ProviderUsage.NotForConversations,
                conflict: true);
        if (request.ReasoningEffort is not null
            && !descriptor.Supports(ProviderCapabilities.ReasoningEffortSelection))
            return SelectionInvalid("This provider does not support thinking-level selection.");

        IReadOnlyList<ProviderModel> models;
        try
        {
            models = await providerAdapters.ListModelsAsync(
                provider with { Model = request.Model! }, cancellationToken);
        }
        catch (Exception exception) when (
            exception is UnsupportedProviderCapabilityException
                or UnsupportedProviderTypeException
                or ProviderUnavailableException
                or ProviderProtocolException
            || (exception is OperationCanceledException
                && !cancellationToken.IsCancellationRequested))
        {
            return new(null, Results.Json(
                new
                {
                    error = "Provider model catalog is unavailable; the channel conversation was not saved."
                },
                statusCode: StatusCodes.Status503ServiceUnavailable));
        }
        var model = models.SingleOrDefault(item =>
            string.Equals(item.Id, request.Model, StringComparison.Ordinal));
        if (model is null)
            return SelectionInvalid(
                "The selected model is not present in the provider model catalog.");
        var reasoningEffort = model.CanonicalReasoningEffort(request.ReasoningEffort);
        if (reasoningEffort is not null
            && (model.SupportedReasoningEfforts is null
                || !model.SupportedReasoningEfforts.Contains(
                    reasoningEffort, StringComparer.Ordinal)))
            return SelectionInvalid(
                "The selected thinking level is not supported by the selected model.");

        return new(new(provider, request.Model!, reasoningEffort), null);
    }

    private static ProviderSelectionValidationResult SelectionInvalid(
        string error,
        bool conflict = false) => new(null,
        conflict ? Conflict(error) : Invalid(error));

    // The binding's project, locked FOR KEY SHARE so project deletion (FOR UPDATE, which
    // refuses bound projects) cannot interleave with this binding write.
    private static async Task<BindingProject?> LockBindingProjectAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, state, default_provider_id
            FROM projects
            WHERE id = @project_id AND owner_user_id = @owner_user_id
            FOR KEY SHARE;
            """, connection, transaction);
        command.Parameters.AddWithValue("project_id", projectId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetGuid(2))
            : null;
    }

    private static IResult? ProjectError(NormalizedBinding input, BindingProject? project) =>
        input.ProjectId is null ? null
        : project is null ? Results.NotFound(new { error = "The project was not found." })
        : project.State != "ready" ? Conflict("The project is still being created.")
        : null;

    // A single route converses in its canonical conversation, so a coding binding's canonical
    // conversation is a coding conversation of its project. A forum's binding conversation is
    // only the template its children are cloned from and stays a plain conversation.
    private static Task MakeCanonicalCodingConversationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid agentId,
        NormalizedBinding input,
        Guid conversationId,
        CancellationToken cancellationToken) =>
        input.RoutingMode == "single"
            ? ChannelConversationControl.MakeCodingConversationAsync(connection, transaction, ownerUserId,
                agentId, input.ProjectId, conversationId, input.DisplayName, cancellationToken)
            : Task.CompletedTask;

    private static async Task<bool> IsCodingConversationOfAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid conversationId,
        Guid projectId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM coding_conversations
                WHERE conversation_id = @conversation_id AND project_id = @project_id);
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("project_id", projectId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    // Without an explicit selection a coding binding starts with the project's pinned provider
    // and model (the same default a project conversation created in Coding mode gets), falling
    // back to the owner's default chat provider when the project pins none.
    private static async Task<bool> TryInsertProjectConversationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid agentId,
        BindingProject project,
        Guid conversationId,
        string displayName,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversations (
                id, owner_user_id, agent_id, title, provider_id, selected_model)
            SELECT @id, @owner_user_id, @agent_id, @title, provider.id,
                   CASE WHEN project.default_provider_id IS NULL THEN NULL ELSE project.default_model END
            FROM projects project
            INNER JOIN providers provider
                ON provider.id = COALESCE(project.default_provider_id, harness_effective_chat_provider(project.owner_user_id))
               AND (provider.owner_user_id IS NULL OR provider.owner_user_id = project.owner_user_id)
            WHERE project.id = @project_id AND project.owner_user_id = @owner_user_id
              AND provider.enabled
            RETURNING id;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("project_id", project.Id);
        command.Parameters.AddWithValue("title",
            ChannelConversationControl.ConversationTitle(displayName, conversationId));
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static Task<bool> InsertConversationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid agentId,
        Guid conversationId,
        string title,
        ValidatedProviderSelection? selection,
        CancellationToken cancellationToken)
        => selection is null
            ? ChannelConversationControl.TryInsertConversationAsync(
                connection, transaction, ownerUserId, agentId, conversationId,
                ChannelConversationControl.ConversationTitle(title, conversationId),
                cancellationToken)
            : TryInsertSelectedConversationAsync(
                connection, transaction, ownerUserId, agentId, conversationId,
                ChannelConversationControl.ConversationTitle(title, conversationId),
                selection, cancellationToken);

    private static async Task<bool> TryInsertSelectedConversationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid agentId,
        Guid conversationId,
        string title,
        ValidatedProviderSelection selection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversations (
                id, owner_user_id, agent_id, title,
                provider_id, selected_model, reasoning_effort)
            SELECT @id, @owner_user_id, @agent_id, @title,
                   p.id, @selected_model, @reasoning_effort
            FROM providers p
            WHERE p.id = @provider_id
              AND (p.owner_user_id IS NULL OR p.owner_user_id = @owner_user_id)
              AND p.enabled
              AND p.type = @provider_type
              AND p.base_url IS NOT DISTINCT FROM @provider_base_url
              AND p.model = @provider_model
              AND p.request_timeout_seconds = @provider_timeout
              AND p.configuration = @provider_configuration::jsonb
            RETURNING id;
            """, connection, transaction);
        AddSelectedConversationParameters(
            command, ownerUserId, selection);
        command.Parameters.AddWithValue("id", conversationId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("title", title);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<StoredProviderSelection?> LockConversationProviderSelectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT provider_id, selected_model, reasoning_effort
            FROM conversations
            WHERE id = @conversation_id AND owner_user_id = @owner_user_id
            FOR UPDATE;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new(
            reader.GetGuid(0), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private static async Task<bool> TryUpdateConversationProviderSelectionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        ValidatedProviderSelection selection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE conversations c
            SET provider_id = p.id,
                selected_model = @selected_model,
                reasoning_effort = @reasoning_effort
            FROM providers p
            WHERE c.id = @conversation_id
              AND c.owner_user_id = @owner_user_id
              AND p.id = @provider_id
              AND (p.owner_user_id IS NULL OR p.owner_user_id = @owner_user_id)
              AND p.enabled
              AND p.type = @provider_type
              AND p.base_url IS NOT DISTINCT FROM @provider_base_url
              AND p.model = @provider_model
              AND p.request_timeout_seconds = @provider_timeout
              AND p.configuration = @provider_configuration::jsonb;
            """, connection, transaction);
        AddSelectedConversationParameters(
            command, ownerUserId, selection);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static void AddSelectedConversationParameters(
        NpgsqlCommand command,
        Guid ownerUserId,
        ValidatedProviderSelection selection)
    {
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("provider_id", selection.Provider.Id);
        command.Parameters.AddWithValue("provider_type", selection.Provider.Type);
        command.Parameters.Add("provider_base_url", NpgsqlDbType.Text).Value =
            (object?)selection.Provider.BaseUrl?.AbsoluteUri ?? DBNull.Value;
        command.Parameters.AddWithValue("provider_model", selection.Provider.Model);
        command.Parameters.AddWithValue(
            "provider_timeout", (int)selection.Provider.RequestTimeout.TotalSeconds);
        command.Parameters.AddWithValue(
            "provider_configuration", selection.Provider.ConfigurationJson);
        command.Parameters.AddWithValue("selected_model", selection.Model);
        command.Parameters.Add("reasoning_effort", NpgsqlDbType.Text).Value =
            (object?)selection.ReasoningEffort ?? DBNull.Value;
    }

    private static async Task InsertBindingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid bindingId,
        Guid accountId,
        Guid agentId,
        Guid conversationId,
        NormalizedBinding input,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_bindings (
                id, owner_user_id, account_id, agent_id, conversation_id,
                display_name, conversation_kind, native_scope_id,
                native_conversation_id, native_thread_id, routing_mode,
                channel_mode, require_agent_name, show_thinking, show_token_usage,
                project_id, attach_diff, multi_user, voice_coalescing, enabled, node_id, node_restricted, disabled_tools,
                active_memory, active_memory_summarize, allow_memory_lookups, voice_stop_phrases, audience_threshold,
                native_conversation_name, native_conversation_name_observed_at)
            VALUES (
                @id, @owner_user_id, @account_id, @agent_id, @conversation_id,
                @display_name, @conversation_kind, @native_scope_id,
                @native_conversation_id, @native_thread_id, @routing_mode,
                @channel_mode, COALESCE(@require_agent_name, FALSE),
                COALESCE(@show_thinking, TRUE),
                COALESCE(@show_token_usage, TRUE), @project_id,
                COALESCE(@attach_diff, FALSE), COALESCE(@multi_user, FALSE),
                COALESCE(@voice_coalescing, @channel_mode = 'voice'), @enabled,
                CASE WHEN @node_set THEN @node_id END, COALESCE(@node_restricted, TRUE), COALESCE(@disabled_tools, '{}'),
                COALESCE(@active_memory, FALSE) AND (NOT COALESCE(@multi_user, FALSE) OR COALESCE(@allow_memory_lookups, FALSE))
                    AND NOT ('memory_search' = ANY (COALESCE(@disabled_tools, '{}'))),
                CASE WHEN @active_memory_summarize_set THEN @active_memory_summarize END,
                COALESCE(@allow_memory_lookups, FALSE) AND COALESCE(@multi_user, FALSE),
                CASE WHEN @channel_mode = 'voice' THEN @voice_stop_phrases END,
                CASE WHEN COALESCE(@multi_user, FALSE) THEN @audience_threshold END,
                @native_conversation_name, CASE WHEN @native_conversation_name IS NOT NULL THEN clock_timestamp() END);
            """, connection, transaction);
        command.Parameters.AddWithValue("account_id", accountId);
        AddBindingParameters(
            command, ownerUserId, bindingId, agentId, conversationId, input);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddBindingParameters(
        NpgsqlCommand command,
        Guid ownerUserId,
        Guid bindingId,
        Guid agentId,
        Guid conversationId,
        NormalizedBinding input)
    {
        command.Parameters.AddWithValue("id", bindingId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("display_name", input.DisplayName);
        command.Parameters.AddWithValue("conversation_kind", input.ConversationKind);
        command.Parameters.AddWithValue(
            "native_scope_id", (object?)input.Address.ScopeId ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "native_conversation_id", input.Address.ConversationId);
        command.Parameters.AddWithValue(
            "native_thread_id", (object?)input.Address.ThreadId ?? DBNull.Value);
        command.Parameters.AddWithValue("routing_mode", input.RoutingMode);
        command.Parameters.AddWithValue("channel_mode", input.ChannelMode);
        command.Parameters.Add("require_agent_name", NpgsqlDbType.Boolean).Value =
            (object?)input.RequireAgentName ?? DBNull.Value;
        command.Parameters.Add("show_thinking", NpgsqlDbType.Boolean).Value =
            (object?)input.ShowThinking ?? DBNull.Value;
        command.Parameters.Add("show_token_usage", NpgsqlDbType.Boolean).Value =
            (object?)input.ShowTokenUsage ?? DBNull.Value;
        command.Parameters.Add("project_id", NpgsqlDbType.Uuid).Value =
            (object?)input.ProjectId ?? DBNull.Value;
        command.Parameters.Add("attach_diff", NpgsqlDbType.Boolean).Value =
            (object?)input.AttachDiff ?? DBNull.Value;
        command.Parameters.Add("multi_user", NpgsqlDbType.Boolean).Value =
            (object?)input.MultiUser ?? DBNull.Value;
        command.Parameters.Add("voice_coalescing", NpgsqlDbType.Boolean).Value =
            (object?)input.VoiceCoalescing ?? DBNull.Value;
        command.Parameters.AddWithValue("enabled", input.Enabled);
        command.Parameters.AddWithValue("node_set", input.Node.Set);
        command.Parameters.Add("node_id", NpgsqlDbType.Uuid).Value = (object?)input.Node.Id ?? DBNull.Value;
        command.Parameters.Add("node_restricted", NpgsqlDbType.Boolean).Value = (object?)input.NodeRestricted ?? DBNull.Value;
        command.Parameters.Add("disabled_tools", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = (object?)input.DisabledTools ?? DBNull.Value;
        command.Parameters.Add("active_memory", NpgsqlDbType.Boolean).Value = (object?)input.ActiveMemory ?? DBNull.Value;
        command.Parameters.AddWithValue("active_memory_summarize_set", input.ActiveMemorySummarize is not null);
        command.Parameters.Add("active_memory_summarize", NpgsqlDbType.Text).Value = (object?)input.ActiveMemorySummarize?.Stored ?? DBNull.Value;
        command.Parameters.Add("allow_memory_lookups", NpgsqlDbType.Boolean).Value = (object?)input.AllowMemoryLookups ?? DBNull.Value;
        command.Parameters.AddWithValue("voice_stop_phrases_set", input.VoiceStopPhrases is not null);
        command.Parameters.Add("voice_stop_phrases", NpgsqlDbType.Array | NpgsqlDbType.Text).Value =
            (object?)input.VoiceStopPhrases?.Stored ?? DBNull.Value;
        command.Parameters.AddWithValue("audience_threshold_set", input.AudienceThreshold.Set);
        command.Parameters.Add("audience_threshold", NpgsqlDbType.Double).Value = (object?)input.AudienceThreshold.Value ?? DBNull.Value;
        command.Parameters.Add("native_conversation_name", NpgsqlDbType.Text).Value =
            (object?)input.ConversationName ?? DBNull.Value;
    }

    private static async Task ReplaceAllowedUsersAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid bindingId,
        IReadOnlyList<NormalizedAllowedUser> users,
        CancellationToken cancellationToken)
    {
        await using (var delete = new NpgsqlCommand("""
            DELETE FROM channel_allowed_users
            WHERE binding_id = @binding_id AND owner_user_id = @owner_user_id;
            """, connection, transaction))
        {
            delete.Parameters.AddWithValue("binding_id", bindingId);
            delete.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        foreach (var user in users)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO channel_allowed_users (
                    id, owner_user_id, binding_id, native_user_id,
                    display_name, enabled)
                VALUES (
                    @id, @owner_user_id, @binding_id, @native_user_id,
                    @display_name, @enabled);
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            insert.Parameters.AddWithValue("owner_user_id", ownerUserId);
            insert.Parameters.AddWithValue("binding_id", bindingId);
            insert.Parameters.AddWithValue("native_user_id", user.NativeUserId);
            insert.Parameters.AddWithValue(
                "display_name", (object?)user.DisplayName ?? DBNull.Value);
            insert.Parameters.AddWithValue("enabled", user.Enabled);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<ChannelBindingResponse>> ReadBindingsAsync(
        IConfiguration configuration,
        Guid ownerUserId,
        Guid? bindingId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT b.id, b.account_id, a.name, a.type, b.agent_id, g.name,
                   b.conversation_id, b.display_name, b.conversation_kind,
                   b.native_scope_id, b.native_conversation_id, b.native_thread_id,
                   b.routing_mode, b.channel_mode, b.show_thinking,
                   b.show_token_usage, b.enabled, b.revision,
                   b.created_at, b.updated_at,
                   c.provider_id, p.name, c.selected_model, c.reasoning_effort,
                   b.native_available, b.native_availability_reason,
                   b.native_observed_at, b.require_agent_name,
                   b.project_id, project.name, b.attach_diff, b.multi_user, b.voice_coalescing, b.node_id, b.node_restricted,
                   b.suspended_reason, b.disabled_tools, b.active_memory, b.active_memory_summarize,
                   b.allow_memory_lookups, b.voice_stop_phrases,
                   b.native_conversation_name, b.native_conversation_name_observed_at, b.audience_threshold
            FROM channel_bindings b
            INNER JOIN channel_accounts a
                ON a.id = b.account_id
            INNER JOIN agents g
                ON g.id = b.agent_id AND g.owner_user_id = b.owner_user_id
            INNER JOIN conversations c
                ON c.id = b.conversation_id AND c.owner_user_id = b.owner_user_id
            INNER JOIN providers p
                ON p.id = c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            LEFT JOIN projects project
                ON project.id = b.project_id AND project.owner_user_id = b.owner_user_id
            WHERE b.owner_user_id = @owner_user_id
              AND (@binding_id IS NULL OR b.id = @binding_id)
            ORDER BY a.name, b.display_name, b.id;

            SELECT u.id, u.binding_id, u.native_user_id, u.display_name,
                   u.enabled, u.created_at, u.updated_at
            FROM channel_allowed_users u
            INNER JOIN channel_bindings b
                ON b.id = u.binding_id AND b.owner_user_id = u.owner_user_id
            WHERE u.owner_user_id = @owner_user_id
              AND (@binding_id IS NULL OR u.binding_id = @binding_id)
            ORDER BY u.native_user_id, u.id;
            """;
        var rows = new List<BindingRow>();
        var users = new Dictionary<Guid, List<ChannelAllowedUserResponse>>();
        await using var ownerDb = await OwnerScopeAsync(configuration, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.Add("binding_id", NpgsqlDbType.Uuid).Value =
            (object?)bindingId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new(
                reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                reader.GetGuid(4), reader.GetString(5), reader.GetGuid(6), reader.GetString(7),
                reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.GetString(12), reader.GetString(13), reader.GetBoolean(14),
                reader.GetBoolean(15), reader.GetBoolean(16), reader.GetInt64(17),
                reader.GetDateTime(18), reader.GetDateTime(19), reader.GetGuid(20),
                reader.GetString(21), reader.GetString(22),
                reader.IsDBNull(23) ? null : reader.GetString(23),
                reader.GetBoolean(24),
                reader.IsDBNull(25) ? null : reader.GetString(25),
                reader.IsDBNull(26) ? null : reader.GetDateTime(26),
                reader.GetBoolean(27),
                reader.IsDBNull(28) ? null : reader.GetGuid(28),
                reader.IsDBNull(29) ? null : reader.GetString(29),
                reader.GetBoolean(30), reader.GetBoolean(31), reader.GetBoolean(32),
                reader.IsDBNull(33) ? null : reader.GetGuid(33), reader.GetBoolean(34),
                reader.IsDBNull(35) ? null : reader.GetString(35), reader.GetFieldValue<string[]>(36),
                reader.GetBoolean(37), ActiveMemorySettings.ApiSummarize(reader.IsDBNull(38) ? null : reader.GetString(38)),
                reader.GetBoolean(39),
                reader.GetString(13) == "voice"
                    ? reader.IsDBNull(40) ? ChannelVoiceStopWord.DefaultPhrases : reader.GetFieldValue<string[]>(40)
                    : [],
                reader.IsDBNull(41) ? null : reader.GetString(41),
                reader.IsDBNull(42) ? null : reader.GetDateTime(42),
                reader.IsDBNull(43) ? null : reader.GetDouble(43)));
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var user = new ChannelAllowedUserResponse(
                reader.GetGuid(0), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetBoolean(4), reader.GetDateTime(5), reader.GetDateTime(6));
            if (!users.TryGetValue(reader.GetGuid(1), out var list))
                users.Add(reader.GetGuid(1), list = []);
            list.Add(user);
        }
        return rows.Select(row => new ChannelBindingResponse(
            row.Id, row.AccountId, row.AccountName, row.ChannelType,
            row.AgentId, row.AgentName, row.ConversationId, row.DisplayName,
            row.ConversationKind, row.NativeScopeId, row.NativeConversationId,
            row.NativeThreadId, row.RoutingMode, row.ChannelMode,
            row.ShowThinking, row.ShowTokenUsage, row.Enabled,
            row.Revision, row.CreatedAt, row.UpdatedAt, row.ProviderId,
            row.ProviderName, row.SelectedModel,
            row.ReasoningEffort,
            row.NativeAvailable, row.NativeAvailabilityReason,
            row.NativeObservedAt, row.RequireAgentName,
            row.ProjectId, row.ProjectName, row.AttachDiff, row.MultiUser, row.VoiceCoalescing,
            users.TryGetValue(row.Id, out var allowed)
                ? allowed.AsReadOnly()
                : Array.Empty<ChannelAllowedUserResponse>(), row.NodeId, NodeRestricted: row.NodeRestricted, SuspendedReason: row.SuspendedReason,
            DisabledTools: row.DisabledTools, ActiveMemory: row.ActiveMemory, ActiveMemorySummarize: row.ActiveMemorySummarize,
            AllowMemoryLookups: row.AllowMemoryLookups, VoiceStopPhrases: row.VoiceStopPhrases,
            NativeConversationName: row.NativeConversationName,
            NativeConversationNameObservedAt: row.NativeConversationNameObservedAt,
            AudienceThreshold: row.AudienceThreshold)).ToArray();
    }

    private static ChannelAccountResponse ReadAccount(NpgsqlDataReader reader)
    {
        var state = ChannelAuthenticationStates.Parse(reader.GetString(4));
        return new(
            reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
            ChannelConfiguration.Parse(reader.GetString(3)), state.ToApi(),
            reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6),
            reader.GetInt64(7), reader.GetDateTime(8), reader.GetDateTime(9),
            reader.GetInt32(10), reader.IsDBNull(11) ? null : reader.GetString(11));
    }

    // The account now, in a scope closed before the caller goes on to native work.
    private static async Task<ChannelAccountRecord?> ReadAccountContextAsync(
        IConfiguration configuration,
        Guid ownerUserId,
        Guid accountId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerScopeAsync(configuration, ownerUserId, cancellationToken);
        return await ReadAccountContextAsync(
            ownerDb.Connection, ownerDb.Transaction, accountId, false, cancellationToken);
    }

    private static async Task<ChannelAccountRecord?> ReadAccountContextAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid accountId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var sql = """
            SELECT id, state_namespace, type, configuration::text,
                   authentication_state, authentication_display_name,
                   enabled, revision, connection_generation
            FROM channel_accounts
            WHERE id = @id AND retired_at IS NULL
            """ + (forUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", accountId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var context = new ChannelAccountContext(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
            ChannelConfiguration.Parse(reader.GetString(3)), reader.GetInt64(8));
        return new(
            context,
            ChannelAuthenticationStates.Parse(reader.GetString(4)),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetBoolean(6), reader.GetInt64(7));
    }

    // Optional native specialization, not another advertised channel feature.
    // Hold credential/process ownership through canonical status commitment and
    // resource retirement; cleanup may not mask a distinct operation failure.
    private static async Task<IResult> WithAuthenticationSuspensionAsync(
        ChannelAdapterCatalog adapters, ChannelAccountContext account,
        Func<Task<IResult>> operation, CancellationToken token, bool required = true)
    {
        IAsyncDisposable? suspension = null;
        Exception? primary = null;
        try
        {
            if (required && adapters.TryResolveCapability<IChannelAuthenticationSuspensionCapability>(
                    account.Type, out var capability))
                suspension = await capability!.BeginAuthenticationSuspensionAsync(account, token);
            return await operation();
        }
        catch (Exception failure) { primary = failure; throw; }
        finally
        {
            if (suspension is not null)
            {
                try { await suspension.DisposeAsync(); }
                catch (Exception cleanup)
                {
                    if (primary is not null)
                        throw new ChannelAuthenticationUnavailableException(
                            "Channel authentication and owned resource retirement failed; reconcile this account before retrying.",
                            new AggregateException(primary, cleanup));
                    throw;
                }
            }
        }
    }

    private static async Task<AuthenticationPersistenceResult> PersistAuthenticationStatusAsync(
        IConfiguration configuration,
        Guid ownerUserId,
        ChannelAccountRecord account,
        ChannelAuthenticationStatus status,
        bool forceRevision,
        CancellationToken cancellationToken)
    {
        var state = status.Authenticated
            ? ChannelAuthenticationState.Authenticated
            : ChannelAuthenticationState.Invalid;
        var needsPersistence = forceRevision
            || account.AuthenticationState != state
            || account.AuthenticationDisplayName != status.DisplayName
            || !status.Authenticated && account.Enabled;
        if (!needsPersistence) return new(account, StatusApplied: true);
        const string sql = """
            UPDATE channel_accounts
            SET authentication_state = @authentication_state,
                authentication_display_name = @display_name,
                enabled = CASE WHEN @authenticated THEN enabled ELSE FALSE END,
                -- A replaced credential ends the generation even though the connection was already disabled.
                connection_generation = connection_generation + CASE WHEN @credential_replaced THEN 1 ELSE 0 END,
                revision = revision + 1,
                updated_at = clock_timestamp()
            WHERE id = @id AND retired_at IS NULL
              AND revision = @expected_revision
            RETURNING enabled, revision;
            """;
        await using var ownerDb = await OwnerScopeAsync(configuration, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", account.Context.Id);
        command.Parameters.AddWithValue("credential_replaced", forceRevision);
        command.Parameters.AddWithValue("expected_revision", account.Revision);
        command.Parameters.AddWithValue("authentication_state", state.ToStorage());
        command.Parameters.AddWithValue(
            "display_name", (object?)status.DisplayName ?? DBNull.Value);
        command.Parameters.AddWithValue("authenticated", status.Authenticated);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            await reader.DisposeAsync();
            if (forceRevision)
                throw new ChannelAuthenticationUnavailableException(
                    "Channel account changed while authentication was being updated.");
            var current = await ReadAccountContextAsync(
                ownerDb.Connection, ownerDb.Transaction, account.Context.Id, false,
                cancellationToken);
            return current is null
                ? throw new ChannelAuthenticationUnavailableException(
                    "Channel account disappeared while authentication was being refreshed.")
                : new(current, StatusApplied: false);
        }
        return new(account with
        {
            AuthenticationState = state,
            AuthenticationDisplayName = status.DisplayName,
            Enabled = reader.GetBoolean(0),
            Revision = reader.GetInt64(1)
        }, StatusApplied: true);
    }

    private static object AuthenticationResponse(
        ChannelAccountRecord account,
        ChannelAuthenticationStatus? status) => new
        {
            accountId = account.Context.Id,
            authenticated = status?.Authenticated ?? account.AuthenticationState.IsReady(),
            state = account.AuthenticationState.ToApi(),
            displayName = status?.DisplayName ?? account.AuthenticationDisplayName,
            account.Enabled,
            account.Revision
        };

    private static Task<OwnerTransaction> OwnerScopeAsync(IConfiguration configuration, Guid ownerUserId, CancellationToken cancellationToken) =>
        OwnerDb.ScopeAsync(ConnectionString(configuration), ownerUserId, cancellationToken);

    private static Task<OwnerTransaction> BeginOwnerAsync(IConfiguration configuration, Guid ownerUserId, CancellationToken cancellationToken) =>
        OwnerDb.BeginAsync(ConnectionString(configuration), ownerUserId, cancellationToken);

    private static string ConnectionString(IConfiguration configuration) =>
        configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException(
                "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    private static IResult Invalid(string error) => Results.BadRequest(new { error });
    private static IResult Conflict(string error) =>
        Results.Conflict(new { error });
    // A new binding without a provider of its own takes the owner's default (their Chat preference, else the instance
    // default), which is returned even when disabled.
    private static IResult DefaultProviderUnavailable() => Results.Json(
        new { error = "Your default chat provider is disabled or not set. Choose a provider for this binding, or another default under Account → Providers." },
        statusCode: StatusCodes.Status503ServiceUnavailable);
    // A fresh conversation for an existing binding keeps the current conversation's provider.
    private static IResult ProviderUnavailable() => Results.Json(
        new { error = "This binding's chat provider is disabled. Choose another provider for the binding." },
        statusCode: StatusCodes.Status503ServiceUnavailable);
    private static IResult ProjectProviderUnavailable() => Conflict(
        "The project's pinned chat provider is disabled. Choose a provider for the binding or change the project's default.");
    private static IResult ProviderSelectionConflict() => Conflict(
        "Provider configuration changed while the channel conversation was being saved. Refresh and try again.");
    private static IResult UnsupportedAuthentication() => Results.Json(
        new { error = "Channel authentication capability is unsupported." },
        statusCode: StatusCodes.Status404NotFound);
    private static IResult AuthenticationUnavailableResult() => Results.Json(
        new { error = "Channel authentication is temporarily unavailable." },
        statusCode: StatusCodes.Status503ServiceUnavailable);
    private static bool AuthenticationUnavailable(
        Exception exception,
        CancellationToken cancellationToken) => exception is
        ChannelAuthenticationUnavailableException or ChannelProtocolException
        or NpgsqlException
        || exception is OperationCanceledException
            && !cancellationToken.IsCancellationRequested;
    private static void PreventCaching(HttpContext context) =>
        context.Response.Headers.CacheControl = "no-store";

    internal sealed record CreateChannelAccountRequest(
        string? Name,
        string? Type,
        JsonElement? Configuration);

    internal sealed record UpdateChannelAccountRequest(
        string? Name,
        JsonElement? Configuration,
        [property: System.Text.Json.Serialization.JsonRequired] bool Enabled,
        [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);

    internal sealed record UpdateVoiceFollowTargetRequest(
        string? UserId,
        [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);

    internal sealed record ConfigureChannelAuthenticationRequest(JsonElement? Credentials);

    internal sealed record StartFreshConversationManagementRequest(
        string? RequestId,
        [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision);

    internal sealed record SaveChannelBindingRequest(
        Guid AccountId,
        Guid AgentId,
        string? DisplayName,
        string? ConversationKind,
        string? NativeScopeId,
        string? NativeConversationId,
        string? NativeThreadId,
        string? RoutingMode,
        string? ChannelMode,
        [property: System.Text.Json.Serialization.JsonRequired] bool Enabled,
        IReadOnlyList<SaveAllowedUserRequest?>? AllowedUsers,
        long? ExpectedRevision = null,
        Guid? ProviderId = null,
        string? Model = null,
        string? ReasoningEffort = null,
        bool? ShowThinking = null,
        bool? ShowTokenUsage = null,
        bool? RequireAgentName = null,
        Guid? ProjectId = null,
        bool? AttachDiff = null,
        bool? MultiUser = null,
        bool? VoiceCoalescing = null,
        NodeSelectionField NodeId = default,
        bool? NodeRestricted = null,
        // Tools switched off for this binding (ChannelToolSwitches); omitted keeps the current set.
        IReadOnlyList<string>? DisabledTools = null,
        // Active memory for this binding (ActiveMemorySettings); omitted keeps the current values.
        bool? ActiveMemory = null,
        string? ActiveMemorySummarize = null,
        // Memory lookups in a multi-user binding (MultiUserMemoryLookups); omitted keeps the current value.
        bool? AllowMemoryLookups = null,
        // A voice binding's stop words (ChannelVoiceStopWord); omitted or null keeps the current list.
        IReadOnlyList<string?>? VoiceStopPhrases = null,
        // A multi-user binding's Audience threshold (ChannelAudienceAdmission); omitted keeps it, null turns it off.
        AudienceThresholdField AudienceThreshold = default);

    internal sealed record SaveAllowedUserRequest(
        string? NativeUserId,
        string? DisplayName,
        bool Enabled = true);

    private sealed record NormalizedBinding(
        string DisplayName,
        string ConversationKind,
        string RoutingMode,
        string ChannelMode,
        ChannelNativeAddress Address,
        bool Enabled,
        bool? ShowThinking,
        bool? ShowTokenUsage,
        bool? RequireAgentName,
        IReadOnlyList<NormalizedAllowedUser> AllowedUsers,
        Guid? ProjectId,
        bool? AttachDiff,
        bool? MultiUser,
        bool? VoiceCoalescing,
        NodeSelectionField Node,
        bool? NodeRestricted,
        string[]? DisabledTools,
        bool? ActiveMemory,
        // Null: keep; otherwise the stored value (null is the agent's setting).
        StoredSummarize? ActiveMemorySummarize,
        bool? AllowMemoryLookups,
        // Null: keep; otherwise the stored list (null is the default list).
        StoredStopPhrases? VoiceStopPhrases,
        // The channel's visible name from the save's own channel lookup; null when the adapter gave none.
        string? ConversationName = null,
        // Not set: keep; otherwise the stored value (null is off).
        AudienceThresholdField AudienceThreshold = default);

    private sealed record StoredSummarize(string? Stored);

    private sealed record StoredStopPhrases(string[]? Stored);

    private sealed record NormalizedAllowedUser(
        string NativeUserId,
        string? DisplayName,
        bool Enabled);

    private sealed record ChannelAccountRecord(
        ChannelAccountContext Context,
        ChannelAuthenticationState AuthenticationState,
        string? AuthenticationDisplayName,
        bool Enabled,
        long Revision)
    {
        internal string Type => Context.Type;
    }

    private sealed record AuthenticationPersistenceResult(
        ChannelAccountRecord Account,
        bool StatusApplied);

    private sealed record ChannelAccountResponse(
        Guid Id,
        string Name,
        string Type,
        JsonElement Configuration,
        string AuthenticationState,
        string? AuthenticationDisplayName,
        bool Enabled,
        long Revision,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        int BindingCount,
        string? VoiceFollowTargetUserId);

    private sealed record ChannelBindingResponse(
        Guid Id,
        Guid AccountId,
        string AccountName,
        string ChannelType,
        Guid AgentId,
        string AgentName,
        Guid ConversationId,
        string DisplayName,
        string ConversationKind,
        string? NativeScopeId,
        string NativeConversationId,
        string? NativeThreadId,
        string RoutingMode,
        string ChannelMode,
        bool ShowThinking,
        bool ShowTokenUsage,
        bool Enabled,
        long Revision,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        Guid ProviderId,
        string ProviderName,
        string SelectedModel,
        string? ReasoningEffort,
        bool NativeAvailable,
        string? NativeAvailabilityReason,
        DateTime? NativeObservedAt,
        bool RequireAgentName,
        Guid? ProjectId,
        string? ProjectName,
        bool AttachDiff,
        bool MultiUser,
        bool VoiceCoalescing,
        IReadOnlyList<ChannelAllowedUserResponse> AllowedUsers,
        Guid? NodeId = null,
        NodeSummary? Node = null,
        bool NodeRestricted = true,
        string? SuspendedReason = null,
        IReadOnlyList<string>? DisabledTools = null,
        bool ActiveMemory = false,
        string ActiveMemorySummarize = ActiveMemorySettings.SummarizeAgent,
        bool AllowMemoryLookups = false,
        // A voice binding's stop words in order (the default list when it has none of its own); empty for text.
        IReadOnlyList<string>? VoiceStopPhrases = null,
        // The channel's visible name as the channel last listed it (ChannelBindingNames), and when; both null when unknown.
        string? NativeConversationName = null,
        DateTime? NativeConversationNameObservedAt = null,
        // A multi-user binding's Audience threshold (0 < value <= 1); null when off, always null on other bindings.
        double? AudienceThreshold = null);

    private static object RotationResponse(
        ChannelConversationRotation rotation,
        bool replayed) => new
        {
            rotation.BindingId,
            rotation.AgentId,
            rotation.PreviousConversationId,
            rotation.ConversationId,
            rotation.BindingRevision,
            replayed,
            rotation.CreatedAt
        };

    private sealed record ChannelAllowedUserResponse(
        Guid Id,
        string NativeUserId,
        string? DisplayName,
        bool Enabled,
        DateTime CreatedAt,
        DateTime UpdatedAt);

    private sealed record BindingRow(
        Guid Id,
        Guid AccountId,
        string AccountName,
        string ChannelType,
        Guid AgentId,
        string AgentName,
        Guid ConversationId,
        string DisplayName,
        string ConversationKind,
        string? NativeScopeId,
        string NativeConversationId,
        string? NativeThreadId,
        string RoutingMode,
        string ChannelMode,
        bool ShowThinking,
        bool ShowTokenUsage,
        bool Enabled,
        long Revision,
        DateTime CreatedAt,
        DateTime UpdatedAt,
        Guid ProviderId,
        string ProviderName,
        string SelectedModel,
        string? ReasoningEffort,
        bool NativeAvailable,
        string? NativeAvailabilityReason,
        DateTime? NativeObservedAt,
        bool RequireAgentName,
        Guid? ProjectId,
        string? ProjectName,
        bool AttachDiff,
        bool MultiUser,
        bool VoiceCoalescing,
        Guid? NodeId,
        bool NodeRestricted,
        string? SuspendedReason,
        string[] DisabledTools,
        bool ActiveMemory,
        string ActiveMemorySummarize,
        bool AllowMemoryLookups,
        string[] VoiceStopPhrases,
        string? NativeConversationName,
        DateTime? NativeConversationNameObservedAt,
        double? AudienceThreshold);

    private sealed record VoiceBindingControl(
        ChannelAccountContext Account,
        bool AccountEnabled,
        ChannelAuthenticationState AuthenticationState,
        bool BindingEnabled,
        bool NativeAvailable,
        string ChannelMode,
        string? ScopeId,
        string ConversationId,
        ChannelVoiceContextRoute Route);

    private sealed record BindingProject(Guid Id, string State, Guid? DefaultProviderId);

    private sealed record ValidatedProviderSelection(
        ProviderConfig Provider,
        string Model,
        string? ReasoningEffort);

    private sealed record StoredProviderSelection(
        Guid ProviderId,
        string Model,
        string? ReasoningEffort)
    {
        internal bool Matches(ValidatedProviderSelection selection) =>
            ProviderId == selection.Provider.Id
            && string.Equals(Model, selection.Model, StringComparison.Ordinal)
            && string.Equals(
                ReasoningEffort, selection.ReasoningEffort, StringComparison.Ordinal);
    }

    private sealed record ProviderSelectionValidationResult(
        ValidatedProviderSelection? Selection,
        IResult? Error);
}
