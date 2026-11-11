using Npgsql;

internal static partial class ChannelManagementEndpoints
{
    private static async Task<IResult> UpdateBindingAllowedUsersAsync(
        Guid bindingId,
        UpdateBindingAllowedUsersRequest request,
        HttpContext httpContext,
        IConfiguration configuration,
        CurrentIdentity identity,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        if (request.ExpectedRevision < 0) return Invalid("Expected revision must be non-negative.");
        IReadOnlyList<NormalizedAllowedUser> users;
        try { users = NormalizeAllowedUsers(request.AllowedUsers); }
        catch (ChannelManagementValidationException exception) { return Invalid(exception.Message); }

        await using var ownerDb = await BeginOwnerAsync(configuration, identity.User.Id, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        if (!await LockBindingOwnerAsync(connection, transaction, identity.User.Id, cancellationToken))
            return ApiErrors.NotFound("channel binding");

        Guid accountId;
        await using (var address = new NpgsqlCommand("""
            SELECT account_id FROM channel_bindings WHERE id=@binding AND owner_user_id=@owner;
            """, connection, transaction))
        {
            address.Parameters.AddWithValue("binding", bindingId);
            address.Parameters.AddWithValue("owner", identity.User.Id);
            if (await address.ExecuteScalarAsync(cancellationToken) is not Guid account) return ApiErrors.NotFound("channel binding");
            accountId = account;
        }
        // Match canonical management/native-fact writers: owner, account, binding.
        // No account readiness or discovery is required to configure its ACL.
        if (await ReadAccountContextAsync(connection, transaction, accountId,
                true, cancellationToken) is null)
            return ApiErrors.NotFound("channel account");

        long revision;
        await using (var binding = new NpgsqlCommand("""
            SELECT revision FROM channel_bindings
            WHERE id=@binding AND owner_user_id=@owner AND account_id=@account FOR UPDATE;
            """, connection, transaction))
        {
            binding.Parameters.AddWithValue("binding", bindingId);
            binding.Parameters.AddWithValue("owner", identity.User.Id);
            binding.Parameters.AddWithValue("account", accountId);
            if (await binding.ExecuteScalarAsync(cancellationToken) is not long current) return ApiErrors.NotFound("channel binding");
            revision = current;
        }
        if (revision != request.ExpectedRevision) return Conflict("This channel binding changed. Refresh it before updating access.");
        if (revision == long.MaxValue) return Conflict("This channel binding revision is exhausted.");

        await ReplaceAllowedUsersAsync(connection, transaction, identity.User.Id, bindingId, users, cancellationToken);
        await using (var update = new NpgsqlCommand("""
            UPDATE channel_bindings SET revision=revision+1,updated_at=clock_timestamp()
            WHERE id=@binding AND owner_user_id=@owner RETURNING revision;
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("binding", bindingId);
            update.Parameters.AddWithValue("owner", identity.User.Id);
            revision = (long)(await update.ExecuteScalarAsync(cancellationToken))!;
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new { bindingId, revision, allowedUsers = users });
    }

    private static async Task<IResult> ReadVoiceParticipantsAsync(
        Guid bindingId,
        HttpContext httpContext,
        IConfiguration configuration,
        CurrentIdentity identity,
        ChannelVoiceContextStore contexts,
        CancellationToken cancellationToken)
    {
        PreventCaching(httpContext);
        var binding = await ReadVoiceBindingAsync(configuration, identity.User.Id, bindingId, cancellationToken);
        if (binding is null) return ApiErrors.NotFound("channel binding");
        if (binding.ChannelMode != "voice") return Invalid("This binding is not a voice channel.");
        if (binding.Account.Type != CloakChannelAdapter.Type)
            return Invalid("Live voice participants are available only for Cloak bindings.");
        if (!binding.BindingEnabled || !binding.AccountEnabled
            || !binding.AuthenticationState.IsReady() || !binding.NativeAvailable)
            return Conflict("Live voice participants require an enabled, available voice binding and an authenticated account.");
        return Results.Ok(new
        {
            context = contexts.ReadParticipants(binding.Account, new(binding.ScopeId!, binding.ConversationId), binding.Route)
        });
    }

    private static IReadOnlyList<NormalizedAllowedUser> NormalizeAllowedUsers(
        IReadOnlyList<SaveAllowedUserRequest?>? allowedUsers)
    {
        if (allowedUsers is null || allowedUsers.Count > ChannelManagementValidation.MaxAllowedUsers)
            throw new ChannelManagementValidationException(
                $"Allowed users must contain no more than {ChannelManagementValidation.MaxAllowedUsers} entries.");
        var users = new List<NormalizedAllowedUser>(allowedUsers.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var user in allowedUsers)
        {
            if (user is null) throw new ChannelManagementValidationException("Allowed users cannot contain null entries.");
            var id = ChannelManagementValidation.ValidateNativeIdentifier(user.NativeUserId, "Native user ID");
            if (!ids.Add(id)) throw new ChannelManagementValidationException("Allowed users cannot repeat a native user ID.");
            users.Add(new(id, ChannelManagementValidation.ValidateOptionalText(user.DisplayName,
                "User display name", ChannelManagementValidation.MaxDisplayNameLength), user.Enabled));
        }
        return users.AsReadOnly();
    }

    internal sealed record UpdateBindingAllowedUsersRequest(
        [property: System.Text.Json.Serialization.JsonRequired] long ExpectedRevision,
        [property: System.Text.Json.Serialization.JsonRequired] IReadOnlyList<SaveAllowedUserRequest?>? AllowedUsers);
}
