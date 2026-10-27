using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Owner-scoped MCP registry, tool pinning and conversation selection (docs/mcp.md). Credentials
/// are write-only: they are stored encrypted (<see cref="CredentialProtector"/>) and only their
/// presence and header names are ever read back for the API.
/// </summary>
internal sealed class McpStore(IConfiguration configuration, CredentialProtector protector) : IMcpOAuthCredentialStore
{
    internal const int MaxServersPerOwner = 64;
    internal const int MaxToolsPerServer = 500;
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");

    internal string ConnectionString => connectionString;

    private const string ServerColumns = """
        s.id, s.owner_user_id, s.name, s.url, s.transport, s.auth_kind, s.allow_private_network, s.trust_annotations,
        s.default_enabled, s.connect_timeout_seconds, s.call_timeout_seconds, s.result_model_bytes, s.protocol_era, s.revision,
        s.server_info::text, s.instructions, s.last_status, s.last_error, s.last_checked_at, s.created_at, s.updated_at,
        CASE WHEN s.auth_kind='oauth' THEN COALESCE(c.oauth_client, false) ELSE c.server_id IS NOT NULL END,
        COALESCE(c.header_names, '{}'), COALESCE(c.has_token, false),
        (SELECT count(*)::int FROM mcp_server_tools t WHERE t.server_id=s.id AND t.removed_at IS NULL),
        (SELECT count(*)::int FROM mcp_server_tools t WHERE t.server_id=s.id AND t.removed_at IS NULL AND t.pending_sha256 IS NOT NULL),
        (SELECT count(*)::int FROM mcp_server_tools t WHERE t.server_id=s.id AND t.removed_at IS NULL AND t.default_enabled),
        c.oauth_issuer, c.oauth_scope, c.oauth_expires_at
        """;

    // The credential of the server's kind: 'oauth' for oauth servers, otherwise 'static'.
    private const string ServerFrom = """
        FROM mcp_servers s LEFT JOIN mcp_credentials c
            ON c.server_id=s.id AND c.kind=CASE WHEN s.auth_kind='oauth' THEN 'oauth' ELSE 'static' END
        """;

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken token)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        return connection;
    }

    // --- Servers -------------------------------------------------------------------------

    internal async Task<IReadOnlyList<McpServerRow>> ListServersAsync(Guid owner, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        return await ListServersAsync(connection, null, owner, token);
    }

    internal static async Task<IReadOnlyList<McpServerRow>> ListServersAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT {ServerColumns} {ServerFrom} WHERE s.owner_user_id=@owner ORDER BY s.name",
            connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(token);
        var servers = new List<McpServerRow>();
        while (await reader.ReadAsync(token)) servers.Add(ReadServer(reader));
        return servers;
    }

    internal async Task<McpServerRow?> GetServerAsync(Guid owner, Guid id, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        return await GetServerAsync(connection, null, owner, id, token);
    }

    private static async Task<McpServerRow?> GetServerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid id, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT {ServerColumns} {ServerFrom} WHERE s.owner_user_id=@owner AND s.id=@id",
            connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadServer(reader) : null;
    }

    internal async Task<McpServerConfig?> GetConfigAsync(Guid owner, Guid id, CancellationToken token) =>
        (await GetServerAsync(owner, id, token))?.Config;

    internal async Task<McpServerConfig?> FindConfigByNameAsync(Guid owner, string name, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand("SELECT id FROM mcp_servers WHERE owner_user_id=@owner AND name=@name", connection);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("name", name);
        return await command.ExecuteScalarAsync(token) is Guid id ? (await GetServerAsync(connection, null, owner, id, token))?.Config : null;
    }

    private static McpServerRow ReadServer(NpgsqlDataReader reader)
    {
        var config = new McpServerConfig(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), new Uri(reader.GetString(3)),
            reader.GetString(4), reader.GetString(5), reader.GetBoolean(6), reader.GetBoolean(7), reader.GetBoolean(8),
            reader.GetInt32(9), reader.GetInt32(10), reader.GetInt32(11), reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.GetInt64(13));
        JsonElement? info = reader.IsDBNull(14) ? null : JsonSerializer.Deserialize<JsonElement>(reader.GetString(14));
        return new(config, info, reader.IsDBNull(15) ? null : reader.GetString(15), reader.GetString(16),
            reader.IsDBNull(17) ? null : reader.GetString(17), reader.IsDBNull(18) ? null : reader.GetDateTime(18),
            reader.GetDateTime(19), reader.GetDateTime(20),
            new(reader.GetBoolean(21), reader.GetFieldValue<string[]>(22), reader.GetBoolean(23),
                reader.IsDBNull(27) ? null : reader.GetString(27), reader.IsDBNull(28) ? null : reader.GetString(28),
                reader.IsDBNull(29) ? null : reader.GetDateTime(29)),
            reader.GetInt32(24), reader.GetInt32(25), reader.GetInt32(26));
    }

    internal async Task<McpServerRow> CreateServerAsync(Guid owner, McpServerInput input, CancellationToken token)
    {
        if (input.Name is null || input.Url is null) throw Invalid(input.Name is null ? "name" : "url", "name and url are required.");
        var settings = Validate(input, null);
        var id = Guid.NewGuid();
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockOwnerAsync(connection, transaction, owner, token);
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM mcp_servers WHERE owner_user_id=@owner", connection, transaction))
        {
            count.Parameters.AddWithValue("owner", owner);
            if ((long)(await count.ExecuteScalarAsync(token))! >= MaxServersPerOwner)
                throw McpException.InvalidField("name", $"At most {MaxServersPerOwner} MCP servers can be configured.");
        }
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO mcp_servers(id, owner_user_id, name, url, transport, auth_kind, allow_private_network, trust_annotations,
                default_enabled, connect_timeout_seconds, call_timeout_seconds, result_model_bytes)
            VALUES(@id, @owner, @name, @url, @transport, @auth, @private, @trust, @default, @connect, @call, @result)
            ON CONFLICT (owner_user_id, name) DO NOTHING
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", owner);
            AddSettings(insert, settings);
            if (await insert.ExecuteNonQueryAsync(token) == 0)
                throw new McpException("name_conflict", $"An MCP server named '{settings.Name}' already exists.");
        }
        await ApplyCredentialAsync(connection, transaction, owner, id, settings.AuthKind, input.Credential, token);
        var row = (await GetServerAsync(connection, transaction, owner, id, token))!;
        await transaction.CommitAsync(token);
        return row;
    }

    /// <returns>The updated server, or null when it does not exist.</returns>
    internal async Task<McpServerRow?> UpdateServerAsync(Guid owner, Guid id, long expectedRevision, McpServerInput input,
        CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var lockRow = new NpgsqlCommand("SELECT revision FROM mcp_servers WHERE id=@id AND owner_user_id=@owner FOR UPDATE",
            connection, transaction))
        {
            lockRow.Parameters.AddWithValue("id", id);
            lockRow.Parameters.AddWithValue("owner", owner);
            if (await lockRow.ExecuteScalarAsync(token) is not long revision) return null;
            if (revision != expectedRevision)
                throw new McpException("revision_conflict", "The MCP server changed. Reload it before saving.");
        }
        var current = (await GetServerAsync(connection, transaction, owner, id, token))!;
        if (input.Name is not null && input.Name != current.Config.Name)
            throw McpException.InvalidField("name",
                "A server's name is its tool prefix and cannot change. Add a new server with the new name and delete this one.");
        var settings = Validate(input, current.Config);
        await using (var update = new NpgsqlCommand("""
            UPDATE mcp_servers SET url=@url, transport=@transport, auth_kind=@auth, allow_private_network=@private,
                trust_annotations=@trust, default_enabled=@default, connect_timeout_seconds=@connect,
                call_timeout_seconds=@call, result_model_bytes=@result, revision=revision+1, updated_at=clock_timestamp(),
                last_status=CASE WHEN url<>@url OR auth_kind<>@auth OR transport<>@transport THEN 'unknown' ELSE last_status END,
                protocol_era=CASE WHEN url<>@url OR transport<>@transport THEN NULL ELSE protocol_era END
            WHERE id=@id AND owner_user_id=@owner
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("owner", owner);
            AddSettings(update, settings);
            await update.ExecuteNonQueryAsync(token);
        }
        await ApplyCredentialAsync(connection, transaction, owner, id, settings.AuthKind, input.Credential, token);
        // Tokens are issued for the server's URL (the RFC 8707 resource): a new URL needs a new sign-in.
        if (settings.AuthKind == McpAuthKinds.OAuth && settings.Url != current.Config.Url)
            await ReplaceOAuthTokensAsync(connection, transaction, owner, id, null, null, token);
        var row = (await GetServerAsync(connection, transaction, owner, id, token))!;
        await transaction.CommitAsync(token);
        return row;
    }

    /// <returns>True when deleted, false on a revision conflict, null when absent.</returns>
    internal async Task<bool?> DeleteServerAsync(Guid owner, Guid id, long? expectedRevision, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            WITH target AS (SELECT id, revision FROM mcp_servers WHERE id=@id AND owner_user_id=@owner FOR UPDATE),
            deleted AS (DELETE FROM mcp_servers s USING target WHERE s.id=target.id
                AND (@revision::bigint IS NULL OR target.revision=@revision) RETURNING s.id)
            SELECT (SELECT count(*) FROM target), (SELECT count(*) FROM deleted)
            """, connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.Add("revision", NpgsqlDbType.Bigint).Value = (object?)expectedRevision ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return reader.GetInt64(0) == 0 ? null : reader.GetInt64(1) == 1;
    }

    private sealed record ServerSettings(string Name, Uri Url, string Transport, string AuthKind, bool AllowPrivateNetwork,
        bool TrustAnnotations, bool DefaultEnabled, int ConnectTimeoutSeconds, int CallTimeoutSeconds, int ResultModelBytes);

    private static ServerSettings Validate(McpServerInput input, McpServerConfig? current)
    {
        var name = input.Name ?? current!.Name;
        if (!McpToolNaming.ValidServerName(name))
            throw Invalid("name", "name must be 1-32 characters of lowercase letters, digits and '-', starting with a letter or digit.");
        var allowPrivate = input.AllowPrivateNetwork ?? current?.AllowPrivateNetwork ?? false;
        var url = input.Url is null ? current!.Url : ParseUrl(input.Url, allowPrivate);
        if (input.Url is null) ParseUrl(url.AbsoluteUri, allowPrivate);
        var transport = input.Transport ?? current?.Transport ?? McpTransports.Auto;
        if (!McpTransports.All.Contains(transport)) throw Invalid("transport", "transport must be auto, streamable_http or sse.");
        var auth = input.AuthKind ?? current?.AuthKind ?? McpAuthKinds.None;
        if (!McpAuthKinds.All.Contains(auth)) throw Invalid("authKind", "authKind must be none, headers, bearer or oauth.");
        var connect = input.ConnectTimeoutSeconds ?? current?.ConnectTimeoutSeconds ?? 30;
        var call = input.CallTimeoutSeconds ?? current?.CallTimeoutSeconds ?? 120;
        var result = input.ResultModelBytes ?? current?.ResultModelBytes ?? 32_768;
        if (connect is < 1 or > 300) throw Invalid("connectTimeoutSeconds", "connectTimeoutSeconds must be 1-300.");
        if (call is < 1 or > 900) throw Invalid("callTimeoutSeconds", "callTimeoutSeconds must be 1-900.");
        if (result is < 1024 or > 262_144) throw Invalid("resultModelBytes", "resultModelBytes must be 1024-262144.");
        return new(name, url, transport, auth, allowPrivate, input.TrustAnnotations ?? current?.TrustAnnotations ?? false,
            input.DefaultEnabled ?? current?.DefaultEnabled ?? false, connect, call, result);
    }

    /// <summary>https anywhere; plain http only with the private-network allowance (the guard then admits only private addresses).</summary>
    internal static Uri ParseUrl(string text, bool allowPrivateNetwork)
    {
        if (text.Length > 2048 || !Uri.TryCreate(text, UriKind.Absolute, out var url)
            || url.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(url.UserInfo) || url.Fragment.Length > 0
            || string.IsNullOrEmpty(url.Host))
            throw Invalid("url", "url must be an absolute https:// URL without credentials or a fragment (http:// only with allowPrivateNetwork).");
        if (url.Scheme == "http" && !allowPrivateNetwork)
            throw Invalid("url", "Plain http:// is allowed only for loopback or LAN servers with allowPrivateNetwork; use https://.");
        return url;
    }

    private static void AddSettings(NpgsqlCommand command, ServerSettings settings)
    {
        command.Parameters.AddWithValue("name", settings.Name);
        command.Parameters.AddWithValue("url", settings.Url.AbsoluteUri);
        command.Parameters.AddWithValue("transport", settings.Transport);
        command.Parameters.AddWithValue("auth", settings.AuthKind);
        command.Parameters.AddWithValue("private", settings.AllowPrivateNetwork);
        command.Parameters.AddWithValue("trust", settings.TrustAnnotations);
        command.Parameters.AddWithValue("default", settings.DefaultEnabled);
        command.Parameters.AddWithValue("connect", settings.ConnectTimeoutSeconds);
        command.Parameters.AddWithValue("call", settings.CallTimeoutSeconds);
        command.Parameters.AddWithValue("result", settings.ResultModelBytes);
    }

    private static async Task LockOwnerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@owner FOR NO KEY UPDATE", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        if (await command.ExecuteScalarAsync(token) is null) throw new McpException("server_not_found", "The owner was not found.");
    }

    private static McpException Invalid(string field, string message) => McpException.InvalidField(field, message, "invalid_server");

    // --- Credentials ---------------------------------------------------------------------

    private static string CredentialData(Guid serverId, string kind) => $"harness:mcp-credential:v1:{serverId:D}:{kind}";

    private async Task ApplyCredentialAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid serverId,
        string authKind, McpCredentialInput? input, CancellationToken token)
    {
        var action = input?.Action ?? "keep";
        if (action is not ("keep" or "replace" or "remove"))
            throw McpException.InvalidField("credential.action", "credential.action must be keep, replace or remove.");
        if (action != "replace" && (input?.Headers is not null || input?.Token is not null || input?.ClientId is not null
            || input?.ClientSecret is not null))
            throw McpException.InvalidField("credential.action", "Credential values are accepted only with credential action replace.");
        // Static credentials belong to the headers and bearer kinds, the OAuth credential to oauth;
        // switching kinds drops the other kind's credential.
        if (authKind != McpAuthKinds.OAuth) await DeleteCredentialAsync(connection, transaction, serverId, "oauth", token);
        if (authKind == McpAuthKinds.OAuth)
        {
            await DeleteCredentialAsync(connection, transaction, serverId, "static", token);
            await ApplyOAuthClientAsync(connection, transaction, owner, serverId, action, input, token);
            return;
        }
        if (input?.ClientId is not null || input?.ClientSecret is not null)
            throw McpException.InvalidField("credential.clientId", "A pre-registered OAuth client applies only to authKind oauth.");
        if (authKind == McpAuthKinds.None)
        {
            if (action == "replace")
                throw McpException.InvalidField("credential.action", "authKind none takes no credential.");
            await DeleteCredentialAsync(connection, transaction, serverId, "static", token);
            return;
        }
        if (action == "remove")
        {
            await DeleteCredentialAsync(connection, transaction, serverId, "static", token);
            return;
        }
        if (action == "keep") return;
        var headers = input!.Headers ?? new Dictionary<string, string>();
        if (McpStaticCredential.ValidateHeaders(headers) is { } error) throw McpException.InvalidField("credential.headers", error);
        if (authKind == McpAuthKinds.Bearer)
        {
            if (!McpStaticCredential.ValidToken(input.Token))
                throw McpException.InvalidField("credential.token",
                    $"A bearer server needs a token of 1-{McpStaticCredential.MaxTokenLength} printable ASCII characters without spaces.");
            if (headers.Keys.Any(name => name.Equals("authorization", StringComparison.OrdinalIgnoreCase)))
                throw McpException.InvalidField("credential.headers", "A bearer server sends its token as the Authorization header; do not add another.");
        }
        else
        {
            if (input.Token is not null) throw McpException.InvalidField("credential.token", "Use authKind bearer for a token.");
            if (headers.Count == 0) throw McpException.InvalidField("credential.headers", "authKind headers needs at least one header.");
        }
        if (!protector.Configured)
            throw new McpException("credential_storage_unavailable",
                $"MCP credentials cannot be saved: the operator has not provided the credential key file ({CredentialProtector.KeyPathSetting}); see docs/configuration.md.");
        var credential = new McpStaticCredential(new Dictionary<string, string>(headers, StringComparer.Ordinal), input.Token);
        var plaintext = credential.Serialize();
        byte[] ciphertext;
        try
        {
            if (plaintext.Length > McpStaticCredential.MaxPlaintextBytes)
                throw McpException.InvalidField("credential", "The credential is too large.");
            ciphertext = protector.Protect(plaintext, CredentialData(serverId, "static"));
        }
        catch (CredentialProtectionException failure) { throw StorageUnavailable(failure); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        await using var upsert = new NpgsqlCommand("""
            INSERT INTO mcp_credentials(server_id, owner_user_id, kind, ciphertext, header_names, has_token)
            VALUES(@server, @owner, 'static', @ciphertext, @names, @token)
            ON CONFLICT (server_id, kind) DO UPDATE SET ciphertext=EXCLUDED.ciphertext, header_names=EXCLUDED.header_names,
                has_token=EXCLUDED.has_token, updated_at=clock_timestamp()
            """, connection, transaction);
        upsert.Parameters.AddWithValue("server", serverId);
        upsert.Parameters.AddWithValue("owner", owner);
        upsert.Parameters.AddWithValue("ciphertext", ciphertext);
        upsert.Parameters.AddWithValue("names", credential.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        upsert.Parameters.AddWithValue("token", credential.Token is not null);
        await upsert.ExecuteNonQueryAsync(token);
    }

    private static async Task DeleteCredentialAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid serverId,
        string kind, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("DELETE FROM mcp_credentials WHERE server_id=@server AND kind=@kind",
            connection, transaction);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("kind", kind);
        await command.ExecuteNonQueryAsync(token);
    }

    // The owner's pre-registered client. Replacing or removing it signs out: tokens and the client
    // registration they carry belong to the previous client.
    private async Task ApplyOAuthClientAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid serverId,
        string action, McpCredentialInput? input, CancellationToken token)
    {
        if (input?.Headers is not null || input?.Token is not null)
            throw McpException.InvalidField(input.Token is not null ? "credential.token" : "credential.headers",
                "An oauth server takes no static headers or token; it signs in instead. Enter a pre-registered client with clientId and clientSecret.");
        if (action == "keep") return;
        if (action == "remove")
        {
            await DeleteCredentialAsync(connection, transaction, serverId, "oauth", token);
            return;
        }
        if (!McpOAuthClient.ValidClientId(input!.ClientId))
            throw McpException.InvalidField("credential.clientId",
                $"credential.clientId must be 1-{McpOAuthClient.MaxClientIdLength} printable ASCII characters without spaces.");
        if (input.ClientSecret is not null && !McpOAuthClient.ValidClientSecret(input.ClientSecret))
            throw McpException.InvalidField("credential.clientSecret",
                $"credential.clientSecret must be 1-{McpOAuthClient.MaxClientSecretLength} printable ASCII characters without spaces, or omitted for a public client.");
        await WriteOAuthAsync(connection, transaction, owner, serverId, new(new(input.ClientId!, input.ClientSecret), null), token);
    }

    private async Task WriteOAuthAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid serverId,
        McpOAuthCredential credential, CancellationToken token)
    {
        if (credential.Client is null && credential.Tokens is null)
        {
            await DeleteCredentialAsync(connection, transaction, serverId, "oauth", token);
            return;
        }
        if (!protector.Configured)
            throw new McpException("credential_storage_unavailable",
                $"MCP credentials cannot be saved: the operator has not provided the credential key file ({CredentialProtector.KeyPathSetting}); see docs/configuration.md.");
        var plaintext = credential.Serialize();
        byte[] ciphertext;
        try
        {
            if (plaintext.Length > McpStaticCredential.MaxPlaintextBytes)
                throw new McpException("invalid_credential", "The OAuth credential is too large to store.");
            ciphertext = protector.Protect(plaintext, CredentialData(serverId, "oauth"));
        }
        catch (CredentialProtectionException failure) { throw StorageUnavailable(failure); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        await using var upsert = new NpgsqlCommand("""
            INSERT INTO mcp_credentials(server_id, owner_user_id, kind, ciphertext, has_token, oauth_client, oauth_issuer, oauth_scope,
                oauth_expires_at)
            VALUES(@server, @owner, 'oauth', @ciphertext, @tokens, @client, @issuer, @scope, @expires)
            ON CONFLICT (server_id, kind) DO UPDATE SET ciphertext=EXCLUDED.ciphertext, has_token=EXCLUDED.has_token,
                oauth_client=EXCLUDED.oauth_client, oauth_issuer=EXCLUDED.oauth_issuer, oauth_scope=EXCLUDED.oauth_scope,
                oauth_expires_at=EXCLUDED.oauth_expires_at, updated_at=clock_timestamp()
            """, connection, transaction);
        upsert.Parameters.AddWithValue("server", serverId);
        upsert.Parameters.AddWithValue("owner", owner);
        upsert.Parameters.AddWithValue("ciphertext", ciphertext);
        upsert.Parameters.AddWithValue("tokens", credential.Tokens is not null);
        upsert.Parameters.AddWithValue("client", credential.Client is not null);
        upsert.Parameters.Add("issuer", NpgsqlDbType.Text).Value =
            credential.Tokens?.AuthorizationServer is { Length: > 0 and <= 2048 } issuer ? issuer : DBNull.Value;
        upsert.Parameters.Add("scope", NpgsqlDbType.Text).Value =
            credential.Tokens?.Scope is { Length: > 0 } scope ? TextBounds.Ellipsize(scope, 4096) : DBNull.Value;
        upsert.Parameters.Add("expires", NpgsqlDbType.TimestampTz).Value =
            credential.Tokens?.ExpiresAt is { } expires ? expires.UtcDateTime : DBNull.Value;
        await upsert.ExecuteNonQueryAsync(token);
    }

    /// <summary>A server's OAuth credential with its version (the stored ciphertext), or null when none is stored.</summary>
    internal sealed record OAuthSnapshot(McpOAuthCredential Credential, byte[] Version);

    public async Task<OAuthSnapshot?> ReadOAuthAsync(Guid owner, Guid serverId, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand(
            "SELECT ciphertext FROM mcp_credentials WHERE server_id=@server AND owner_user_id=@owner AND kind='oauth'", connection);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) is byte[] ciphertext ? new(DecryptOAuth(serverId, ciphertext), ciphertext) : null;
    }

    private McpOAuthCredential DecryptOAuth(Guid serverId, byte[] ciphertext)
    {
        byte[] plaintext;
        try { plaintext = protector.Unprotect(ciphertext, CredentialData(serverId, "oauth"), McpStaticCredential.MaxPlaintextBytes); }
        catch (CredentialProtectionException failure) when (failure.Failure != CredentialProtectionFailure.Unavailable)
        {
            throw new McpException("invalid_credential", failure.Failure == CredentialProtectionFailure.KeyChanged
                ? "The saved OAuth credential was encrypted with a different credential key. Sign in again (and re-enter a pre-registered client) in Settings → MCP servers."
                : "The saved OAuth credential could not be decrypted. Sign in again in Settings → MCP servers.");
        }
        catch (CredentialProtectionException failure) { throw StorageUnavailable(failure); }
        try { return McpOAuthCredential.Deserialize(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    /// <summary>
    /// Replaces the stored tokens (null deletes them), keeping the pre-registered client. With
    /// <paramref name="expected"/>, only while the stored credential is still that version (a refresh
    /// based on it, or an invalidation of it); false when it changed. The server must still be oauth.
    /// </summary>
    public async Task<bool> ReplaceOAuthTokensAsync(Guid owner, Guid serverId, byte[]? expected, McpOAuthTokens? tokens,
        CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var server = new NpgsqlCommand(
            "SELECT 1 FROM mcp_servers WHERE id=@server AND owner_user_id=@owner AND auth_kind='oauth' FOR SHARE", connection, transaction))
        {
            server.Parameters.AddWithValue("server", serverId);
            server.Parameters.AddWithValue("owner", owner);
            if (await server.ExecuteScalarAsync(token) is null) return false;
        }
        var replaced = await ReplaceOAuthTokensAsync(connection, transaction, owner, serverId, expected, tokens, token);
        await transaction.CommitAsync(token);
        return replaced;
    }

    private async Task<bool> ReplaceOAuthTokensAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        Guid serverId, byte[]? expected, McpOAuthTokens? tokens, CancellationToken token)
    {
        byte[]? current;
        await using (var read = new NpgsqlCommand(
            "SELECT ciphertext FROM mcp_credentials WHERE server_id=@server AND kind='oauth' FOR UPDATE", connection, transaction))
        {
            read.Parameters.AddWithValue("server", serverId);
            current = await read.ExecuteScalarAsync(token) as byte[];
        }
        if (expected is not null && (current is null || !CryptographicOperations.FixedTimeEquals(current, expected))) return false;
        McpOAuthClient? client = null;
        // An unreadable credential (another key, damaged) has no usable client to keep.
        if (current is not null)
            try { client = DecryptOAuth(serverId, current).Client; }
            catch (McpException failure) when (failure.Code == "invalid_credential") { }
        await WriteOAuthAsync(connection, transaction, owner, serverId, new(client, tokens), token);
        return true;
    }

    /// <summary>The decrypted static credential, or null when none is stored.</summary>
    internal async Task<McpStaticCredential?> ReadCredentialAsync(Guid owner, Guid serverId, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand(
            "SELECT ciphertext FROM mcp_credentials WHERE server_id=@server AND owner_user_id=@owner AND kind='static'", connection);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("owner", owner);
        if (await command.ExecuteScalarAsync(token) is not byte[] ciphertext) return null;
        byte[] plaintext;
        try { plaintext = protector.Unprotect(ciphertext, CredentialData(serverId, "static"), McpStaticCredential.MaxPlaintextBytes); }
        catch (CredentialProtectionException failure) when (failure.Failure != CredentialProtectionFailure.Unavailable)
        {
            throw new McpException("invalid_credential", failure.Failure == CredentialProtectionFailure.KeyChanged
                ? "The saved MCP credential was encrypted with a different credential key. Enter it again in Settings → MCP servers."
                : "The saved MCP credential could not be decrypted. Enter it again in Settings → MCP servers.");
        }
        catch (CredentialProtectionException failure) { throw StorageUnavailable(failure); }
        try { return McpStaticCredential.Deserialize(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static McpException StorageUnavailable(CredentialProtectionException failure) => new("credential_storage_unavailable",
        $"MCP credential storage is unavailable: {failure.Detail} See docs/configuration.md.");

    // --- Connection state ----------------------------------------------------------------

    internal async Task RecordConnectionAsync(Guid owner, Guid serverId, long revision, string status, string? error,
        string? protocolEra, JsonElement? serverInfo, string? instructions, bool discovery, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand($"""
            UPDATE mcp_servers SET last_status=@status, last_error=@error, last_checked_at=clock_timestamp()
                {(discovery ? ", protocol_era=@era, server_info=@info, instructions=@instructions" : "")}
            WHERE id=@server AND owner_user_id=@owner AND revision=@revision
            """, connection);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.Add("error", NpgsqlDbType.Text).Value = error is null ? DBNull.Value : TextBounds.Ellipsize(TextBounds.Repair(error), 2000);
        if (discovery)
        {
            command.Parameters.Add("era", NpgsqlDbType.Text).Value = (object?)protocolEra ?? DBNull.Value;
            command.Parameters.Add("info", NpgsqlDbType.Jsonb).Value = serverInfo is { } info ? info.GetRawText() : DBNull.Value;
            command.Parameters.Add("instructions", NpgsqlDbType.Text).Value = BoundInstructions(instructions) is { } bounded ? bounded : DBNull.Value;
        }
        await command.ExecuteNonQueryAsync(token);
    }

    internal const int MaxInstructionBytes = 2048;

    // Server instructions are untrusted text bounded to 2 KiB of UTF-8.
    internal static string? BoundInstructions(string? instructions)
    {
        if (string.IsNullOrWhiteSpace(instructions)) return null;
        var text = TextBounds.Repair(instructions.Trim());
        while (System.Text.Encoding.UTF8.GetByteCount(text) > MaxInstructionBytes)
            text = TextBounds.Ellipsize(text, Math.Max(1, text.Length - Math.Max(1, (System.Text.Encoding.UTF8.GetByteCount(text) - MaxInstructionBytes) / 3)));
        return text;
    }

    // --- Tools -----------------------------------------------------------------------------

    internal sealed record ReconcileOutcome(int Added, int Changed, int Removed, IReadOnlyList<string> Diagnostics);

    /// <summary>
    /// Records a complete tool listing: new tools are pinned (off by default), a changed definition
    /// is held as pending while the pinned one stays active, tools absent from the listing are marked
    /// removed, and model-facing name collisions are refused with a diagnostic.
    /// </summary>
    internal async Task<ReconcileOutcome> ReconcileToolsAsync(Guid owner, Guid serverId, long revision,
        IReadOnlyList<McpAdvertisedTool> tools, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        string serverName;
        bool trust;
        await using (var lockServer = new NpgsqlCommand(
            "SELECT name, trust_annotations FROM mcp_servers WHERE id=@server AND owner_user_id=@owner AND revision=@revision FOR UPDATE",
            connection, transaction))
        {
            lockServer.Parameters.AddWithValue("server", serverId);
            lockServer.Parameters.AddWithValue("owner", owner);
            lockServer.Parameters.AddWithValue("revision", revision);
            await using var reader = await lockServer.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                throw new McpException("revision_conflict", "The MCP server changed while its tools were listed; list them again.");
            (serverName, trust) = (reader.GetString(0), reader.GetBoolean(1));
        }
        var existing = new Dictionary<string, (string Pinned, string? Pending, bool Removed)>(StringComparer.Ordinal);
        await using (var select = new NpgsqlCommand(
            "SELECT tool_name, definition_sha256, pending_sha256, removed_at IS NOT NULL FROM mcp_server_tools WHERE server_id=@server",
            connection, transaction))
        {
            select.Parameters.AddWithValue("server", serverId);
            await using var reader = await select.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                existing[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3));
        }
        var diagnostics = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int added = 0, changed = 0, removed = 0;
        foreach (var tool in tools)
        {
            if (!McpToolNaming.ValidToolName(tool.Name))
            {
                diagnostics.Add($"Skipped a tool with an invalid name ('{TextBounds.BoundDiagnostic(tool.Name, 60)}').");
                continue;
            }
            if (!seen.Add(tool.Name))
            {
                diagnostics.Add($"The server listed '{TextBounds.BoundDiagnostic(tool.Name, 60)}' more than once; the first definition is used.");
                continue;
            }
            if (seen.Count > MaxToolsPerServer)
            {
                diagnostics.Add($"Only the first {MaxToolsPerServer} tools are recorded.");
                break;
            }
            var definition = tool.Definition();
            var sha = McpCanonicalJson.Sha256(definition);
            if (!existing.TryGetValue(tool.Name, out var current))
            {
                await PinAsync(connection, transaction, owner, serverId, serverName, tool, definition, sha, insert: true,
                    readOnly: trust && tool.ReadOnlyHint == true, token);
                added++;
                continue;
            }
            // A pending change that the server reverts is dropped; any other change waits for approval.
            await using var update = new NpgsqlCommand("""
                UPDATE mcp_server_tools SET last_seen_at=clock_timestamp(), removed_at=NULL,
                    schema_error=CASE WHEN removed_at IS NOT NULL AND input_schema IS NOT NULL THEN @marker ELSE schema_error END,
                    pending_definition=CASE WHEN @sha=definition_sha256 THEN NULL
                        WHEN @sha=pending_sha256 THEN pending_definition ELSE @definition END,
                    pending_sha256=CASE WHEN @sha=definition_sha256 THEN NULL ELSE @sha END
                WHERE server_id=@server AND tool_name=@tool
                """, connection, transaction);
            update.Parameters.AddWithValue("server", serverId);
            update.Parameters.AddWithValue("tool", tool.Name);
            update.Parameters.AddWithValue("sha", sha);
            update.Parameters.AddWithValue("marker", CollisionPending);
            update.Parameters.Add("definition", NpgsqlDbType.Jsonb).Value = definition.ToJsonString();
            await update.ExecuteNonQueryAsync(token);
            if (sha != current.Pinned && sha != current.Pending) changed++;
        }
        var missing = existing.Where(entry => !entry.Value.Removed && !seen.Contains(entry.Key)).Select(entry => entry.Key).ToArray();
        if (missing.Length > 0)
        {
            await using var remove = new NpgsqlCommand(
                "UPDATE mcp_server_tools SET removed_at=clock_timestamp() WHERE server_id=@server AND tool_name=ANY(@tools)",
                connection, transaction);
            remove.Parameters.AddWithValue("server", serverId);
            remove.Parameters.AddWithValue("tools", missing);
            removed = await remove.ExecuteNonQueryAsync(token);
        }
        await ResolveCollisionsAsync(connection, transaction, owner, token);
        await transaction.CommitAsync(token);
        return new(added, changed, removed, diagnostics);
    }

    // Writes the pinned columns from a definition (a new tool, or an approved pending change)
    // and records its advertised form for run snapshots.
    private static async Task PinAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid serverId,
        string serverName, McpAdvertisedTool tool, JsonObject definition, string sha, bool insert, bool readOnly,
        CancellationToken token)
    {
        var advertised = McpAdvertisedDefinition.Derive(serverName, tool);
        var sql = insert
            ? """
              INSERT INTO mcp_server_tools(server_id, owner_user_id, tool_name, harness_name, title, description, input_schema,
                  output_schema, annotations, definition_sha256, pinned_definition, read_only, schema_error, token_estimate)
              VALUES(@server, @owner, @tool, @harness, @title, @description, @input, @output, @annotations, @sha, @pinned,
                  @read_only, @error, @estimate)
              """
            : """
              UPDATE mcp_server_tools SET title=@title, description=@description, input_schema=@input, output_schema=@output,
                  annotations=@annotations, definition_sha256=@sha, pinned_definition=@pinned, pending_definition=NULL, pending_sha256=NULL,
                  schema_error=@error, token_estimate=@estimate
              WHERE server_id=@server AND tool_name=@tool
              """;
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("server", serverId);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("tool", tool.Name);
            command.Parameters.AddWithValue("harness", advertised.HarnessName);
            command.Parameters.Add("title", NpgsqlDbType.Text).Value = (object?)advertised.Title ?? DBNull.Value;
            command.Parameters.AddWithValue("description", advertised.Description);
            command.Parameters.Add("input", NpgsqlDbType.Jsonb).Value = advertised.InputSchema is { } input ? input.GetRawText() : DBNull.Value;
            command.Parameters.Add("output", NpgsqlDbType.Jsonb).Value = definition["outputSchema"]?.ToJsonString() ?? (object)DBNull.Value;
            command.Parameters.Add("annotations", NpgsqlDbType.Jsonb).Value =
                definition["annotations"] is JsonObject annotations ? annotations.ToJsonString() : DBNull.Value;
            command.Parameters.AddWithValue("sha", sha);
            command.Parameters.Add("pinned", NpgsqlDbType.Jsonb).Value = definition.ToJsonString();
            command.Parameters.AddWithValue("read_only", readOnly);
            // An advertisable pin first claims its name provisionally; ResolveCollisionsAsync decides.
            command.Parameters.AddWithValue("error", advertised.SchemaError ?? CollisionPending);
            command.Parameters.Add("estimate", NpgsqlDbType.Integer).Value = (object?)advertised.TokenEstimate ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(token);
        }
        if (advertised.InputSchema is not { } schema) return;
        await using var record = new NpgsqlCommand("""
            INSERT INTO mcp_tool_definitions(server_id, tool_name, definition_sha256, harness_name, description, input_schema)
            VALUES(@server, @tool, @sha, @harness, @description, @input) ON CONFLICT DO NOTHING
            """, connection, transaction);
        record.Parameters.AddWithValue("server", serverId);
        record.Parameters.AddWithValue("tool", tool.Name);
        record.Parameters.AddWithValue("sha", sha);
        record.Parameters.AddWithValue("harness", advertised.HarnessName);
        record.Parameters.AddWithValue("description", advertised.Description);
        record.Parameters.Add("input", NpgsqlDbType.Jsonb).Value = schema.GetRawText();
        await record.ExecuteNonQueryAsync(token);
    }

    private const string CollisionPending = "Name collision check pending.";

    // Among an owner's present tools with a safe schema, the first seen keeps a model-facing name;
    // the others carry a collision diagnostic until it is free again. Losers are marked before
    // winners are cleared so the advertised-name unique index holds after every statement.
    private static async Task ResolveCollisionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            WITH ranked AS (
                SELECT server_id, tool_name, harness_name,
                    row_number() OVER (PARTITION BY harness_name ORDER BY first_seen_at, server_id, tool_name) AS rank,
                    first_value(tool_name) OVER (PARTITION BY harness_name ORDER BY first_seen_at, server_id, tool_name) AS winner
                FROM mcp_server_tools WHERE owner_user_id=@owner AND removed_at IS NULL AND input_schema IS NOT NULL)
            UPDATE mcp_server_tools t SET schema_error=left('Name collision: ''' || r.harness_name
                || ''' is already the name of MCP tool ''' || r.winner || '''; this tool is not advertised.', 1000)
            FROM ranked r WHERE t.server_id=r.server_id AND t.tool_name=r.tool_name AND r.rank>1;
            WITH ranked AS (
                SELECT server_id, tool_name,
                    row_number() OVER (PARTITION BY harness_name ORDER BY first_seen_at, server_id, tool_name) AS rank
                FROM mcp_server_tools WHERE owner_user_id=@owner AND removed_at IS NULL AND input_schema IS NOT NULL)
            UPDATE mcp_server_tools t SET schema_error=NULL
            FROM ranked r WHERE t.server_id=r.server_id AND t.tool_name=r.tool_name AND r.rank=1 AND t.schema_error IS NOT NULL;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <param name="Pinned">The pinned definition as advertised; the other definition fields are what Harness derived.</param>
    internal sealed record ToolRow(string Name, string HarnessName, string? Title, string Description, JsonElement? InputSchema,
        JsonElement? OutputSchema, JsonElement? Annotations, string DefinitionSha256, JsonElement? PendingDefinition,
        string? PendingSha256, bool DefaultEnabled, bool ReadOnly, string? SchemaError, int? TokenEstimate,
        DateTime FirstSeenAt, DateTime LastSeenAt, DateTime? RemovedAt, JsonElement Pinned);

    internal const string ToolColumns = """
        tool_name, harness_name, title, description, input_schema::text, output_schema::text, annotations::text, definition_sha256,
        pending_definition::text, pending_sha256, default_enabled, read_only, schema_error, token_estimate, first_seen_at,
        last_seen_at, removed_at, pinned_definition::text
        """;

    internal static ToolRow ReadTool(NpgsqlDataReader reader, int offset = 0)
    {
        JsonElement? Json(int index) => reader.IsDBNull(offset + index) ? null : JsonSerializer.Deserialize<JsonElement>(reader.GetString(offset + index));
        string? Text(int index) => reader.IsDBNull(offset + index) ? null : reader.GetString(offset + index);
        return new(reader.GetString(offset), reader.GetString(offset + 1), Text(2), reader.GetString(offset + 3), Json(4), Json(5),
            Json(6), reader.GetString(offset + 7), Json(8), Text(9), reader.GetBoolean(offset + 10), reader.GetBoolean(offset + 11),
            Text(12), reader.IsDBNull(offset + 13) ? null : reader.GetInt32(offset + 13), reader.GetDateTime(offset + 14),
            reader.GetDateTime(offset + 15), reader.IsDBNull(offset + 16) ? null : reader.GetDateTime(offset + 16), Json(17)!.Value);
    }

    /// <returns>The server's tools (present first, then removed), or null when the server does not exist.</returns>
    internal async Task<IReadOnlyList<ToolRow>?> ListToolsAsync(Guid owner, Guid serverId, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using (var exists = new NpgsqlCommand("SELECT 1 FROM mcp_servers WHERE id=@server AND owner_user_id=@owner", connection))
        {
            exists.Parameters.AddWithValue("server", serverId);
            exists.Parameters.AddWithValue("owner", owner);
            if (await exists.ExecuteScalarAsync(token) is null) return null;
        }
        await using var command = new NpgsqlCommand(
            $"SELECT {ToolColumns} FROM mcp_server_tools WHERE server_id=@server ORDER BY removed_at IS NOT NULL, harness_name, tool_name",
            connection);
        command.Parameters.AddWithValue("server", serverId);
        await using var reader = await command.ExecuteReaderAsync(token);
        var tools = new List<ToolRow>();
        while (await reader.ReadAsync(token)) tools.Add(ReadTool(reader));
        return tools;
    }

    internal async Task<ToolRow?> UpdateToolAsync(Guid owner, Guid serverId, string toolName, bool? defaultEnabled, bool? readOnly,
        CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var command = new NpgsqlCommand($"""
            UPDATE mcp_server_tools SET default_enabled=COALESCE(@default, default_enabled), read_only=COALESCE(@read_only, read_only)
            WHERE server_id=@server AND owner_user_id=@owner AND tool_name=@tool
            RETURNING {ToolColumns}
            """, connection);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("tool", toolName);
        command.Parameters.Add("default", NpgsqlDbType.Boolean).Value = (object?)defaultEnabled ?? DBNull.Value;
        command.Parameters.Add("read_only", NpgsqlDbType.Boolean).Value = (object?)readOnly ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadTool(reader) : null;
    }

    /// <summary>Accepts a tool's pending definition: it becomes the pinned, advertised one for later runs.</summary>
    internal async Task<ToolRow?> ApproveToolAsync(Guid owner, Guid serverId, string toolName, string expectedPendingSha256,
        CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        string serverName;
        string? pending;
        string? pendingSha;
        await using (var select = new NpgsqlCommand("""
            SELECT s.name, t.pending_definition::text, t.pending_sha256 FROM mcp_server_tools t JOIN mcp_servers s ON s.id=t.server_id
            WHERE t.server_id=@server AND t.owner_user_id=@owner AND t.tool_name=@tool FOR UPDATE OF t
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("server", serverId);
            select.Parameters.AddWithValue("owner", owner);
            select.Parameters.AddWithValue("tool", toolName);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            (serverName, pending, pendingSha) = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2));
        }
        if (pending is null || pendingSha is null)
            throw new McpException("no_pending_change", "This tool has no pending definition change to approve.");
        // The owner approves what they reviewed; a definition that changed again needs a new review.
        if (!string.Equals(pendingSha, expectedPendingSha256, StringComparison.OrdinalIgnoreCase))
            throw new McpException("pending_changed",
                "The server changed this tool's pending definition after it was reviewed. Review the new definition before approving it.");
        using var document = JsonDocument.Parse(pending);
        var tool = McpAdvertisedTool.FromDefinition(document.RootElement);
        await PinAsync(connection, transaction, owner, serverId, serverName, tool, tool.Definition(), pendingSha, insert: false,
            readOnly: false, token);
        await ResolveCollisionsAsync(connection, transaction, owner, token);
        await using var reread = new NpgsqlCommand($"SELECT {ToolColumns} FROM mcp_server_tools WHERE server_id=@server AND tool_name=@tool",
            connection, transaction);
        reread.Parameters.AddWithValue("server", serverId);
        reread.Parameters.AddWithValue("tool", toolName);
        ToolRow row;
        await using (var reader = await reread.ExecuteReaderAsync(token))
        {
            await reader.ReadAsync(token);
            row = ReadTool(reader);
        }
        await transaction.CommitAsync(token);
        return row;
    }

    // --- Execution ---------------------------------------------------------------------------

    /// <summary>What a call needs at dispatch: the live server configuration and the tool's current flags.</summary>
    internal sealed record CallTarget(McpServerConfig Server, string ToolName, bool ReadOnly, bool Present);

    internal async Task<CallTarget?> GetCallTargetAsync(Guid owner, Guid serverId, string toolName, CancellationToken token)
    {
        await using var connection = await OpenAsync(token);
        var server = await GetServerAsync(connection, null, owner, serverId, token);
        if (server is null) return null;
        await using var command = new NpgsqlCommand(
            "SELECT read_only, removed_at IS NULL FROM mcp_server_tools WHERE server_id=@server AND tool_name=@tool", connection);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("tool", toolName);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(server.Config, toolName, reader.GetBoolean(0), reader.GetBoolean(1)) : null;
    }
}
