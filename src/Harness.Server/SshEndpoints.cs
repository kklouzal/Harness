/// <summary>
/// Devices → SSH (docs/design/ssh-implementation.md section 6). Every route acts on the signed-in account's own keys
/// and hosts; another account's IDs answer as absent. Private keys are accepted once and never returned.
/// </summary>
internal static class SshEndpoints
{
    internal sealed record CreateKeyRequest(string? Name, GenerateKeyRequest? Generate, ImportKeyRequest? Import);
    internal sealed record GenerateKeyRequest(string? Algorithm);
    internal sealed record ImportKeyRequest(string? PrivateKey, string? Passphrase);
    internal sealed record RenameKeyRequest(string? Name);
    internal sealed record HostRequest(string? Name, string? Address, int? Port, string? Username, Guid? KeyId, string? Platform,
        string[]? Tags, string? Notes, bool? Enabled, long? ExpectedRevision);
    internal sealed record TestRequest(string? AcceptFingerprint);

    internal static void MapSshEndpoints(this WebApplication app)
    {
        app.MapGet("/api/devices/ssh", ListAsync);
        app.MapPost("/api/devices/ssh/keys", CreateKeyAsync);
        app.MapPatch("/api/devices/ssh/keys/{id:guid}", RenameKeyAsync);
        app.MapDelete("/api/devices/ssh/keys/{id:guid}", DeleteKeyAsync);
        app.MapPost("/api/devices/ssh/hosts", CreateHostAsync);
        app.MapPut("/api/devices/ssh/hosts/{id:guid}", UpdateHostAsync);
        app.MapDelete("/api/devices/ssh/hosts/{id:guid}", DeleteHostAsync);
        app.MapPost("/api/devices/ssh/hosts/{id:guid}/test", TestHostAsync);
    }

    private static IResult Refused(int status, string code, string message, string? field = null, object? detail = null) =>
        Results.Json(new { error = message, code, field, detail }, statusCode: status);

    private static IResult NotFound(string what) => Refused(StatusCodes.Status404NotFound, "not_found", $"That SSH {what} does not exist.");

    private static async Task<IResult> ListAsync(CurrentIdentity identity, SshService ssh, IOwnerRuntimes runtimes, CancellationToken token)
    {
        var owner = identity.User.Id;
        var keys = await ssh.Store.ListKeysAsync(owner, token);
        var hosts = await ssh.Store.ListHostsAsync(owner, token);
        var reason = UnavailableReason(ssh, runtimes);
        return Results.Ok(new
        {
            available = reason is null,
            unavailableReason = reason,
            keys = keys.Select(KeyView),
            hosts = hosts.Select(HostView)
        });
    }

    private static string? UnavailableReason(SshService ssh, IOwnerRuntimes runtimes)
    {
        if (runtimes is UnsupportedOwnerRuntimes)
            return "Harness opens SSH connections from an account's execution environment. " + OwnerRuntimeUnavailableException.NoRuntimeMessage;
        return ssh.CredentialStorageAvailable(out var detail) ? null
            : $"Harness cannot store private keys: the credential key is not available ({detail}). An Administrator must provide it.";
    }

    private static object KeyView(SshKeyRecord key) => new
    {
        id = key.Id,
        name = key.Name,
        algorithm = key.Algorithm,
        publicKey = key.PublicKey,
        fingerprint = key.Fingerprint,
        origin = key.Origin,
        createdAt = key.CreatedAt,
        hosts = key.Hosts
    };

    private static object HostView(SshHostRecord host) => new
    {
        id = host.Id,
        name = host.Name,
        address = host.Address,
        port = host.Port,
        username = host.Username,
        keyId = host.KeyId,
        keyName = host.KeyName,
        platform = host.Platform,
        tags = host.Tags,
        notes = host.Notes,
        enabled = host.Enabled,
        state = host.State,
        hostKey = host.Pin is { } pin ? new { algorithm = pin.Algorithm, fingerprint = pin.Fingerprint, pinnedAt = pin.PinnedAt } : null,
        mismatch = host.MismatchFingerprint is { } seen ? new { fingerprint = seen, at = host.MismatchAt } : null,
        lastStatus = host.LastStatus,
        lastCheckedAt = host.LastCheckedAt,
        revision = host.Revision,
        createdAt = host.CreatedAt,
        updatedAt = host.UpdatedAt
    };

    private static async Task<IResult> CreateKeyAsync(CreateKeyRequest request, CurrentIdentity identity, SshService ssh, AccountStore accounts,
        CancellationToken token)
    {
        var owner = identity.User.Id;
        if (!ssh.CredentialStorageAvailable(out var detail))
            return Refused(StatusCodes.Status503ServiceUnavailable, "credential_storage_unavailable",
                $"Harness cannot store private keys: the credential key is not available ({detail}). An Administrator must provide it.");
        if ((request.Generate is null) == (request.Import is null))
            return Refused(StatusCodes.Status400BadRequest, "invalid_key", "Send either generate or import.");
        try
        {
            var name = SshStore.NormalizeKeyName(request.Name);
            var (material, publicKey) = request.Generate is { } generate
                ? SshKeys.Generate(generate.Algorithm ?? SshKeys.GenerateEd25519)
                : SshKeys.Import(request.Import!.PrivateKey ?? "", request.Import.Passphrase);
            var id = Guid.NewGuid();
            var ciphertext = ssh.ProtectKey(id, material);
            var key = await ssh.Store.CreateKeyAsync(owner, id, name, publicKey, ciphertext, request.Generate is null ? "imported" : "generated", token);
            await accounts.AuditAsync(owner, "ssh.key.create", owner, "ssh_key", "success",
                new { keyId = id, origin = key.Origin, algorithm = key.Algorithm, fingerprint = key.Fingerprint }, token);
            return Results.Created($"/api/devices/ssh/keys/{id}", KeyView(key));
        }
        catch (SshKeys.SshKeyException exception)
        {
            return Refused(StatusCodes.Status400BadRequest, exception.Code, exception.Message, exception.Code == "key_passphrase_required" ? "passphrase" : "privateKey");
        }
        catch (SshStoreException exception) { return StoreRefusal(exception); }
    }

    private static IResult StoreRefusal(SshStoreException exception) => exception.Code switch
    {
        "name_taken" or "key_in_use" or "revision_conflict" => Refused(StatusCodes.Status409Conflict, exception.Code, exception.Message, exception.Field, exception.Detail),
        "ssh_key_limit" or "ssh_host_limit" => Refused(StatusCodes.Status409Conflict, exception.Code, exception.Message),
        _ => Refused(StatusCodes.Status400BadRequest, exception.Code, exception.Message, exception.Field, exception.Detail)
    };

    private static async Task<IResult> RenameKeyAsync(Guid id, RenameKeyRequest request, CurrentIdentity identity, SshService ssh, CancellationToken token)
    {
        try
        {
            if (!await ssh.Store.RenameKeyAsync(identity.User.Id, id, SshStore.NormalizeKeyName(request.Name), token)) return NotFound("key");
            var key = (await ssh.Store.ListKeysAsync(identity.User.Id, token)).FirstOrDefault(key => key.Id == id);
            return key is null ? NotFound("key") : Results.Ok(KeyView(key));
        }
        catch (SshStoreException exception) { return StoreRefusal(exception); }
    }

    private static async Task<IResult> DeleteKeyAsync(Guid id, CurrentIdentity identity, SshService ssh, AccountStore accounts, CancellationToken token)
    {
        try
        {
            if (!await ssh.Store.DeleteKeyAsync(identity.User.Id, id, token)) return NotFound("key");
            await accounts.AuditAsync(identity.User.Id, "ssh.key.delete", identity.User.Id, "ssh_key", "success", new { keyId = id }, token);
            return Results.NoContent();
        }
        catch (SshStoreException exception) { return StoreRefusal(exception); }
    }

    private static SshHostInput Input(HostRequest request) => new(request.Name ?? "", request.Address ?? "", request.Port ?? 22,
        request.Username ?? "", request.KeyId ?? Guid.Empty, request.Platform ?? "", request.Tags ?? [], request.Notes ?? "", request.Enabled ?? true);

    private static async Task<IResult> CreateHostAsync(HostRequest request, CurrentIdentity identity, SshService ssh, AccountStore accounts,
        CancellationToken token)
    {
        try
        {
            var host = await ssh.Store.CreateHostAsync(identity.User.Id, Guid.NewGuid(), Input(request), token);
            await accounts.AuditAsync(identity.User.Id, "ssh.host.create", identity.User.Id, "ssh_host", "success", new { hostId = host.Id }, token);
            return Results.Created($"/api/devices/ssh/hosts/{host.Id}", HostView(host));
        }
        catch (SshStoreException exception) { return StoreRefusal(exception); }
    }

    private static async Task<IResult> UpdateHostAsync(Guid id, HostRequest request, CurrentIdentity identity, SshService ssh, CancellationToken token)
    {
        if (request.ExpectedRevision is not > 0)
            return Refused(StatusCodes.Status400BadRequest, "invalid_host", "expectedRevision is required.", "expectedRevision");
        try
        {
            var host = await ssh.Store.UpdateHostAsync(identity.User.Id, id, request.ExpectedRevision.Value, Input(request), token);
            return host is null ? NotFound("host") : Results.Ok(HostView(host));
        }
        catch (SshStoreException exception) { return StoreRefusal(exception); }
    }

    private static async Task<IResult> DeleteHostAsync(Guid id, CurrentIdentity identity, SshService ssh, AccountStore accounts, CancellationToken token)
    {
        if (!await ssh.Store.DeleteHostAsync(identity.User.Id, id, token)) return NotFound("host");
        await accounts.AuditAsync(identity.User.Id, "ssh.host.delete", identity.User.Id, "ssh_host", "success", new { hostId = id }, token);
        return Results.NoContent();
    }

    private static async Task<IResult> TestHostAsync(Guid id, TestRequest? request, CurrentIdentity identity, SshService ssh, IOwnerRuntimes runtimes,
        AccountStore accounts, CancellationToken token)
    {
        var owner = identity.User.Id;
        if (UnavailableReason(ssh, runtimes) is { } reason) return Refused(StatusCodes.Status503ServiceUnavailable, "ssh_unavailable", reason);
        var host = await ssh.Store.ReadHostAsync(owner, id, token);
        if (host is null) return NotFound("host");
        var accept = request?.AcceptFingerprint?.Trim();
        if (accept is not null && !System.Text.RegularExpressions.Regex.IsMatch(accept, "^SHA256:[A-Za-z0-9+/]{43}\\z"))
            return Refused(StatusCodes.Status400BadRequest, "invalid_fingerprint", "acceptFingerprint must be an SHA256: fingerprint.", "acceptFingerprint");
        OwnerRuntimeLease lease;
        try { lease = await runtimes.AcquireAsync(owner, OwnerRuntimePurpose.Ssh, token); }
        catch (OwnerRuntimeUnavailableException exception)
        {
            return Refused(StatusCodes.Status503ServiceUnavailable, exception.Code, $"The execution environment is unavailable: {exception.Message}");
        }
        SshTestOutcome outcome;
        await using (lease) outcome = await ssh.TestAsync(lease.Runtime, owner, host, accept, token);
        if (outcome.Matches && outcome.HostKeyFingerprint is { } fingerprint && host.Pin?.Fingerprint != fingerprint)
            await accounts.AuditAsync(owner, "ssh.host.pin", owner, "ssh_host", "success", new { hostId = id, fingerprint, replaced = host.Pin?.Fingerprint }, token);
        var current = await ssh.Store.ReadHostAsync(owner, id, token);
        return Results.Ok(new
        {
            status = outcome.Status,
            hostKey = outcome.HostKeyFingerprint is null ? null : new { algorithm = outcome.HostKeyAlgorithm, fingerprint = outcome.HostKeyFingerprint },
            pinned = outcome.Pinned,
            matches = outcome.Matches,
            auth = outcome.Auth,
            error = outcome.Error,
            host = current is null ? null : HostView(current)
        });
    }
}
