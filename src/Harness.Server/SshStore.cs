using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

internal sealed record SshKeyRecord(Guid Id, string Name, string Algorithm, string PublicKey, string Fingerprint, string Origin,
    DateTimeOffset CreatedAt, IReadOnlyList<string> Hosts);

internal sealed record SshHostKeyPin(string Algorithm, byte[] Key, string Fingerprint, DateTimeOffset PinnedAt);

internal sealed record SshHostRecord(Guid Id, string Name, string Address, int Port, string Username, Guid KeyId, string KeyName,
    string Platform, IReadOnlyList<string> Tags, string Notes, bool Enabled, SshHostKeyPin? Pin, string? MismatchFingerprint,
    DateTimeOffset? MismatchAt, string? LastStatus, DateTimeOffset? LastCheckedAt, long Revision, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    internal string Target => $"{Username}@{(Address.Contains(':') ? $"[{Address}]" : Address)}:{Port}";
    internal string State => !Enabled ? SshHostStates.Disabled : Pin is null ? SshHostStates.NotPinned : SshHostStates.Ready;
}

internal static class SshHostStates
{
    internal const string Ready = "ready";
    internal const string NotPinned = "not_pinned";
    internal const string Disabled = "disabled";
}

internal sealed record SshHostInput(string Name, string Address, int Port, string Username, Guid KeyId, string Platform,
    IReadOnlyList<string> Tags, string Notes, bool Enabled);

/// <summary>A refusal a person or the API can act on; <see cref="Field"/> names the input at fault.</summary>
internal sealed class SshStoreException(string code, string message, string? field = null, object? detail = null) : Exception(message)
{
    internal string Code { get; } = code;
    internal string? Field { get; } = field;
    internal object? Detail { get; } = detail;
}

/// <summary>
/// Persistence for SSH keys and hosts (docs/design/ssh-implementation.md section 3). Every statement runs in the
/// owner's transaction under row-level security; another owner's IDs read as absent.
/// </summary>
internal sealed partial class SshStore(string connectionString)
{
    internal const int MaximumKeys = 64;
    internal const int MaximumHosts = 256;
    internal const int MaximumTags = 16;
    internal const int MaximumNotes = 2000;
    internal static readonly IReadOnlySet<string> Platforms = new HashSet<string>(StringComparer.Ordinal) { "linux", "routeros", "windows", "other" };

    internal string ConnectionString => connectionString;

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,62}$")]
    internal static partial Regex HostNamePattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,31}$")]
    internal static partial Regex TagPattern();

    // Printable, no whitespace: RouterOS options (admin+ct) and Windows domains (DOMAIN\user) included.
    [GeneratedRegex(@"^[\x21-\x7e]{1,64}$")]
    private static partial Regex UsernamePattern();

    internal static SshHostInput Normalize(SshHostInput input)
    {
        var name = (input.Name ?? "").Trim().ToLowerInvariant();
        if (!HostNamePattern().IsMatch(name))
            throw new SshStoreException("invalid_host", "The name uses lowercase letters, digits, '.', '_' and '-', starting with a letter or digit, at most 63 characters.", "name");
        var address = (input.Address ?? "").Trim();
        if (address.StartsWith('[') && address.EndsWith(']')) address = address[1..^1];
        if (!TcpRelay.IsValidTarget(address, input.Port))
            throw new SshStoreException("invalid_host", input.Port is < 1 or > 65_535
                ? "The port must be between 1 and 65535." : "The address must be a hostname or an IP address.", input.Port is < 1 or > 65_535 ? "port" : "address");
        var username = (input.Username ?? "").Trim();
        if (!UsernamePattern().IsMatch(username))
            throw new SshStoreException("invalid_host", "The user name is 1–64 printable characters without spaces.", "username");
        if (!Platforms.Contains(input.Platform ?? ""))
            throw new SshStoreException("invalid_host", "The platform must be linux, routeros, windows or other.", "platform");
        var tags = (input.Tags ?? []).Select(tag => (tag ?? "").Trim().ToLowerInvariant()).Where(tag => tag.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (tags.Length > MaximumTags || tags.Any(tag => !TagPattern().IsMatch(tag)))
            throw new SshStoreException("invalid_host", $"At most {MaximumTags} tags, each lowercase letters, digits, '.', '_' or '-', at most 32 characters.", "tags");
        var notes = (input.Notes ?? "").Replace("\r\n", "\n").Trim();
        if (notes.Length > MaximumNotes || notes.Any(c => char.IsControl(c) && c is not '\n' and not '\t'))
            throw new SshStoreException("invalid_host", $"Notes are at most {MaximumNotes} characters of text.", "notes");
        return input with { Name = name, Address = address, Username = username, Tags = tags, Notes = notes };
    }

    internal static string NormalizeKeyName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length is < 1 or > 64 || trimmed.Any(char.IsControl))
            throw new SshStoreException("invalid_key", "The key name is 1–64 characters.", "name");
        return trimmed;
    }

    private const string HostColumns = """
        h.id,h.name,h.address,h.port,h.username,h.key_id,k.name,h.platform,h.tags,h.notes,h.enabled,
        h.host_key_algorithm,h.host_key,h.host_key_fingerprint,h.pinned_at,h.mismatch_fingerprint,h.mismatch_at,
        h.last_status,h.last_checked_at,h.revision,h.created_at,h.updated_at
        """;

    private static SshHostRecord ReadHost(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetGuid(5),
        reader.GetString(6), reader.GetString(7), reader.GetFieldValue<string[]>(8), reader.GetString(9), reader.GetBoolean(10),
        reader.IsDBNull(12) ? null : new SshHostKeyPin(reader.GetString(11), reader.GetFieldValue<byte[]>(12), reader.GetString(13),
            reader.GetFieldValue<DateTimeOffset>(14)),
        reader.IsDBNull(15) ? null : reader.GetString(15), reader.IsDBNull(16) ? null : reader.GetFieldValue<DateTimeOffset>(16),
        reader.IsDBNull(17) ? null : reader.GetString(17), reader.IsDBNull(18) ? null : reader.GetFieldValue<DateTimeOffset>(18),
        reader.GetInt64(19), reader.GetFieldValue<DateTimeOffset>(20), reader.GetFieldValue<DateTimeOffset>(21));

    internal async Task<IReadOnlyList<SshHostRecord>> ListHostsAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT {HostColumns} FROM ssh_hosts h JOIN ssh_keys k ON k.id=h.key_id AND k.owner_user_id=h.owner_user_id
            WHERE h.owner_user_id=@owner ORDER BY h.name
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        var hosts = new List<SshHostRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) hosts.Add(ReadHost(reader));
        return hosts;
    }

    internal async Task<SshHostRecord?> ReadHostAsync(Guid owner, Guid id, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        return await ReadHostAsync(scope.Connection, scope.Transaction, owner, id, false, cancellationToken);
    }

    private static async Task<SshHostRecord?> ReadHostAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid id,
        bool lockRow, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT {HostColumns} FROM ssh_hosts h JOIN ssh_keys k ON k.id=h.key_id AND k.owner_user_id=h.owner_user_id
            WHERE h.owner_user_id=@owner AND h.id=@id {(lockRow ? "FOR NO KEY UPDATE OF h" : "")}
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadHost(reader) : null;
    }

    /// <summary>True when the owner has at least one enabled host: the condition for offering the ssh tool.</summary>
    internal static async Task<bool> HasEnabledHostsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM ssh_hosts WHERE owner_user_id=@owner AND enabled)", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task<bool> HasEnabledHostsAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        return await HasEnabledHostsAsync(scope.Connection, scope.Transaction, owner, cancellationToken);
    }

    internal async Task<IReadOnlyList<SshKeyRecord>> ListKeysAsync(Guid owner, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT k.id,k.name,k.algorithm,k.public_key,k.fingerprint,k.origin,k.created_at,
                COALESCE((SELECT array_agg(h.name ORDER BY h.name) FROM ssh_hosts h
                          WHERE h.key_id=k.id AND h.owner_user_id=k.owner_user_id),'{}')
            FROM ssh_keys k WHERE k.owner_user_id=@owner ORDER BY lower(k.name)
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        var keys = new List<SshKeyRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            keys.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetFieldValue<DateTimeOffset>(6), reader.GetFieldValue<string[]>(7)));
        return keys;
    }

    internal async Task<byte[]?> ReadKeyCiphertextAsync(Guid owner, Guid keyId, CancellationToken cancellationToken)
    {
        await using var scope = await OwnerDb.ScopeAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT private_key FROM ssh_keys WHERE owner_user_id=@owner AND id=@id", scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", keyId);
        return await command.ExecuteScalarAsync(cancellationToken) as byte[];
    }

    // One writer per owner for the limits: the owner's account row, locked as elsewhere (FOR NO KEY UPDATE).
    private static async Task LockOwnerAsync(OwnerTransaction transaction, Guid owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@owner FOR NO KEY UPDATE",
            transaction.Connection, transaction.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
            throw new SshStoreException("account_missing", "The account no longer exists.");
    }

    private static async Task<long> CountAsync(OwnerTransaction transaction, string table, Guid owner, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table} WHERE owner_user_id=@owner",
            transaction.Connection, transaction.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal async Task<SshKeyRecord> CreateKeyAsync(Guid owner, Guid id, string name, SshKeys.PublicKey publicKey, byte[] ciphertext,
        string origin, CancellationToken cancellationToken)
    {
        await using var transaction = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        await LockOwnerAsync(transaction, owner, cancellationToken);
        if (await CountAsync(transaction, "ssh_keys", owner, cancellationToken) >= MaximumKeys)
            throw new SshStoreException("ssh_key_limit", $"An account can hold at most {MaximumKeys} SSH keys.");
        await using var command = new NpgsqlCommand("""
            INSERT INTO ssh_keys(id,owner_user_id,name,algorithm,public_key,fingerprint,private_key,origin)
            VALUES(@id,@owner,@name,@algorithm,@public,@fingerprint,@private,@origin)
            RETURNING created_at
            """, transaction.Connection, transaction.Transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("algorithm", publicKey.Algorithm);
        command.Parameters.AddWithValue("public", publicKey.Line);
        command.Parameters.AddWithValue("fingerprint", publicKey.Fingerprint);
        command.Parameters.AddWithValue("private", ciphertext);
        command.Parameters.AddWithValue("origin", origin);
        DateTimeOffset created;
        try { created = new DateTimeOffset(DateTime.SpecifyKind((DateTime)(await command.ExecuteScalarAsync(cancellationToken))!, DateTimeKind.Utc)); }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new SshStoreException("name_taken", "Another key already has this name.", "name");
        }
        await transaction.CommitAsync(cancellationToken);
        return new(id, name, publicKey.Algorithm, publicKey.Line, publicKey.Fingerprint, origin, created, []);
    }

    internal async Task<bool> RenameKeyAsync(Guid owner, Guid id, string name, CancellationToken cancellationToken)
    {
        await using var transaction = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("UPDATE ssh_keys SET name=@name WHERE owner_user_id=@owner AND id=@id",
            transaction.Connection, transaction.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", name);
        int changed;
        try { changed = await command.ExecuteNonQueryAsync(cancellationToken); }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new SshStoreException("name_taken", "Another key already has this name.", "name");
        }
        await transaction.CommitAsync(cancellationToken);
        return changed == 1;
    }

    /// <summary>False when absent. A key that hosts use is refused with their names, and nothing changes.</summary>
    internal async Task<bool> DeleteKeyAsync(Guid owner, Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        await using (var users = new NpgsqlCommand(
            "SELECT array_agg(name ORDER BY name) FROM ssh_hosts WHERE owner_user_id=@owner AND key_id=@id",
            transaction.Connection, transaction.Transaction))
        {
            users.Parameters.AddWithValue("owner", owner);
            users.Parameters.AddWithValue("id", id);
            if (await users.ExecuteScalarAsync(cancellationToken) is string[] { Length: > 0 } names)
                throw new SshStoreException("key_in_use", $"Hosts use this key: {string.Join(", ", names)}. Give them another key first.",
                    detail: new { hosts = names });
        }
        await using var command = new NpgsqlCommand("DELETE FROM ssh_keys WHERE owner_user_id=@owner AND id=@id",
            transaction.Connection, transaction.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", id);
        int deleted;
        try { deleted = await command.ExecuteNonQueryAsync(cancellationToken); }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            // A host assigned the key after the check above.
            throw new SshStoreException("key_in_use", "A host uses this key. Give it another key first.");
        }
        await transaction.CommitAsync(cancellationToken);
        return deleted == 1;
    }

    internal async Task<SshHostRecord> CreateHostAsync(Guid owner, Guid id, SshHostInput input, CancellationToken cancellationToken)
    {
        input = Normalize(input);
        await using var transaction = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        await LockOwnerAsync(transaction, owner, cancellationToken);
        if (await CountAsync(transaction, "ssh_hosts", owner, cancellationToken) >= MaximumHosts)
            throw new SshStoreException("ssh_host_limit", $"An account can register at most {MaximumHosts} SSH hosts.");
        await using var command = new NpgsqlCommand("""
            INSERT INTO ssh_hosts(id,owner_user_id,name,address,port,username,key_id,platform,tags,notes,enabled)
            SELECT @id,@owner,@name,@address,@port,@username,k.id,@platform,@tags,@notes,@enabled
            FROM ssh_keys k WHERE k.id=@key AND k.owner_user_id=@owner
            """, transaction.Connection, transaction.Transaction);
        AddHostParameters(command, owner, input);
        command.Parameters.AddWithValue("id", id);
        await ExecuteHostWriteAsync(command, cancellationToken);
        var created = await ReadHostAsync(transaction.Connection, transaction.Transaction, owner, id, false, cancellationToken)
                      ?? throw new InvalidOperationException("The created host was not readable.");
        await transaction.CommitAsync(cancellationToken);
        return created;
    }

    /// <summary>Null when absent. A changed address or port clears the pin: the identity being reached changed.</summary>
    internal async Task<SshHostRecord?> UpdateHostAsync(Guid owner, Guid id, long expectedRevision, SshHostInput input,
        CancellationToken cancellationToken)
    {
        input = Normalize(input);
        await using var transaction = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        var current = await ReadHostAsync(transaction.Connection, transaction.Transaction, owner, id, true, cancellationToken);
        if (current is null) return null;
        if (current.Revision != expectedRevision)
            throw new SshStoreException("revision_conflict", "This host changed since it was loaded. Reload and try again.",
                detail: new { revision = current.Revision });
        var clearPin = !string.Equals(current.Address, input.Address, StringComparison.OrdinalIgnoreCase) || current.Port != input.Port;
        await using var command = new NpgsqlCommand($"""
            UPDATE ssh_hosts h SET name=@name,address=@address,port=@port,username=@username,key_id=k.id,platform=@platform,
                tags=@tags,notes=@notes,enabled=@enabled,revision=h.revision+1,updated_at=clock_timestamp()
                {(clearPin ? ",host_key_algorithm=NULL,host_key=NULL,host_key_fingerprint=NULL,pinned_at=NULL,mismatch_fingerprint=NULL,mismatch_at=NULL,last_status=NULL,last_checked_at=NULL" : "")}
            FROM ssh_keys k WHERE h.owner_user_id=@owner AND h.id=@id AND k.id=@key AND k.owner_user_id=@owner
            """, transaction.Connection, transaction.Transaction);
        AddHostParameters(command, owner, input);
        command.Parameters.AddWithValue("id", id);
        await ExecuteHostWriteAsync(command, cancellationToken);
        var updated = await ReadHostAsync(transaction.Connection, transaction.Transaction, owner, id, false, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    private static void AddHostParameters(NpgsqlCommand command, Guid owner, SshHostInput input)
    {
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("name", input.Name);
        command.Parameters.AddWithValue("address", input.Address);
        command.Parameters.AddWithValue("port", input.Port);
        command.Parameters.AddWithValue("username", input.Username);
        command.Parameters.AddWithValue("key", input.KeyId);
        command.Parameters.AddWithValue("platform", input.Platform);
        command.Parameters.Add("tags", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = input.Tags.ToArray();
        command.Parameters.AddWithValue("notes", input.Notes);
        command.Parameters.AddWithValue("enabled", input.Enabled);
    }

    private static async Task ExecuteHostWriteAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        int changed;
        try { changed = await command.ExecuteNonQueryAsync(cancellationToken); }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new SshStoreException("name_taken", "Another host already has this name.", "name");
        }
        // The key join matched nothing: the key is not this owner's (or the host vanished, which the caller ruled out).
        if (changed != 1) throw new SshStoreException("invalid_host", "Choose one of your SSH keys.", "keyId");
    }

    internal async Task<bool> DeleteHostAsync(Guid owner, Guid id, CancellationToken cancellationToken)
    {
        await using var transaction = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("DELETE FROM ssh_hosts WHERE owner_user_id=@owner AND id=@id",
            transaction.Connection, transaction.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", id);
        var deleted = await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return deleted == 1;
    }

    /// <summary>
    /// Pins the key observed at <paramref name="address"/>:<paramref name="port"/>, only while the host still names that
    /// address and port. False when it moved or vanished meanwhile, and nothing changes.
    /// </summary>
    internal async Task<bool> PinAsync(Guid owner, Guid id, string address, int port, string algorithm, byte[] key, string fingerprint,
        CancellationToken cancellationToken)
    {
        await using var transaction = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE ssh_hosts SET host_key_algorithm=@algorithm,host_key=@key,host_key_fingerprint=@fingerprint,pinned_at=clock_timestamp(),
                mismatch_fingerprint=NULL,mismatch_at=NULL,revision=revision+1,updated_at=clock_timestamp()
            WHERE owner_user_id=@owner AND id=@id AND lower(address)=lower(@address) AND port=@port
            """, transaction.Connection, transaction.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("address", address);
        command.Parameters.AddWithValue("port", port);
        command.Parameters.AddWithValue("algorithm", algorithm);
        command.Parameters.AddWithValue("key", key);
        command.Parameters.AddWithValue("fingerprint", fingerprint);
        var pinned = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        await transaction.CommitAsync(cancellationToken);
        return pinned;
    }

    /// <summary>
    /// An observation, not a configuration change: no revision. A mismatch is recorded only against the pin it
    /// contradicts, so a re-pin in between is not overwritten with a stale warning.
    /// </summary>
    internal async Task RecordOutcomeAsync(Guid owner, Guid id, string status, string? pinnedFingerprint, string? mismatchFingerprint,
        CancellationToken cancellationToken)
    {
        await using var transaction = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand("""
            UPDATE ssh_hosts SET last_status=@status,last_checked_at=clock_timestamp(),
                mismatch_fingerprint=CASE WHEN @mismatch IS NULL THEN mismatch_fingerprint ELSE @mismatch END,
                mismatch_at=CASE WHEN @mismatch IS NULL THEN mismatch_at ELSE clock_timestamp() END
            WHERE owner_user_id=@owner AND id=@id
              AND (@mismatch IS NULL OR host_key_fingerprint IS NOT DISTINCT FROM @pinned)
            """, transaction.Connection, transaction.Transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.Add("pinned", NpgsqlDbType.Text).Value = (object?)pinnedFingerprint ?? DBNull.Value;
        command.Parameters.Add("mismatch", NpgsqlDbType.Text).Value = (object?)mismatchFingerprint ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
