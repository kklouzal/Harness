using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// The instance's MCP registry, tool pinning and credentials (docs/mcp.md): instance configuration
/// an Administrator manages, read on behalf of every consuming owner. Credentials are write-only:
/// they are stored encrypted (<see cref="CredentialProtector"/>) and only their presence and header
/// names are ever read back for the API. Consumers get the projection in <see cref="McpSelectionStore"/>.
/// </summary>
internal sealed class McpStore(IConfiguration configuration, CredentialProtector protector) : IMcpOAuthCredentialStore
{
    internal const int MaxServers = 64;
    internal const int MaxToolsPerServer = 500;
    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required.");

    // What a connection or a call needs (McpServerConfig): no counts, no JSON. ReadConfig reads ordinals 0-15.
    private const string ConfigColumns = """
        s.id, s.enabled, s.name, s.url, s.transport, s.auth_kind, s.allow_private_network, s.trust_annotations,
        s.default_enabled, s.connect_timeout_seconds, s.call_timeout_seconds, s.result_model_bytes, s.protocol_era, s.revision,
        s.credential_generation, s.credential_mode='per_account'
        """;

    private const string ServerColumns = ConfigColumns + """
        ,
        s.server_info::text, s.instructions, s.last_status, s.last_error, s.last_checked_at, s.created_at, s.updated_at,
        CASE WHEN s.auth_kind='oauth' THEN COALESCE(c.oauth_client, false) ELSE c.server_id IS NOT NULL END,
        COALESCE(c.header_names, '{}'), COALESCE(c.has_token, false),
        (SELECT count(*)::int FROM mcp_server_tools t WHERE t.server_id=s.id AND t.removed_at IS NULL),
        (SELECT count(*)::int FROM mcp_server_tools t WHERE t.server_id=s.id AND t.removed_at IS NULL AND t.pending_sha256 IS NOT NULL),
        (SELECT count(*)::int FROM mcp_server_tools t WHERE t.server_id=s.id AND t.removed_at IS NULL AND t.default_enabled),
        s.offer_prompts, s.capabilities::text,
        (SELECT count(*)::int FROM mcp_server_prompts p WHERE p.server_id=s.id AND p.removed_at IS NULL),
        s.resource_count, s.resource_template_count, s.resource_counts_complete,
        c.oauth_issuer, c.oauth_scope, c.oauth_expires_at, s.retired_at IS NOT NULL,
        CASE WHEN s.credential_mode='per_account' THEN harness_mcp_account_credential_count(s.id) ELSE 0 END
        """;

    // The credential of the server's kind: 'oauth' for oauth servers, otherwise 'static'.
    private const string ServerFrom = """
        FROM mcp_servers s LEFT JOIN mcp_credentials c
            ON c.server_id=s.id AND c.kind=CASE WHEN s.auth_kind='oauth' THEN 'oauth' ELSE 'static' END
        """;

    internal string ConnectionString => connectionString;

    /// <summary>An owner's scope for reads and independent statements (the MCP services' own statements use it too).</summary>
    internal Task<OwnerTransaction> ScopeAsync(Guid owner, CancellationToken token) =>
        OwnerDb.ScopeAsync(connectionString, owner, token);

    /// <summary>An owner's transaction for atomic work; it rolls back unless committed.</summary>
    internal Task<OwnerTransaction> BeginAsync(Guid owner, CancellationToken token) =>
        OwnerDb.BeginAsync(connectionString, owner, token);

    // --- Servers -------------------------------------------------------------------------

    internal async Task<IReadOnlyList<McpServerRow>> ListServersAsync(CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        return await ListServersAsync(connection, null, token);
    }

    /// <summary>The present servers. Row-level security does not apply: this is instance configuration.</summary>
    internal static async Task<IReadOnlyList<McpServerRow>> ListServersAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT {ServerColumns} {ServerFrom} WHERE s.retired_at IS NULL ORDER BY s.name",
            connection, transaction);
        return await ReadServersAsync(command, token);
    }

    /// <summary>Removed servers among <paramref name="ids"/>, which a selection still names.</summary>
    internal static async Task<IReadOnlyList<McpServerRow>> ListRetiredAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid[] ids, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT {ServerColumns} {ServerFrom} WHERE s.retired_at IS NOT NULL AND s.id=ANY(@ids) ORDER BY s.name",
            connection, transaction);
        command.Parameters.AddWithValue("ids", ids);
        return await ReadServersAsync(command, token);
    }

    private static async Task<IReadOnlyList<McpServerRow>> ReadServersAsync(NpgsqlCommand command, CancellationToken token)
    {
        await using var reader = await command.ExecuteReaderAsync(token);
        var servers = new List<McpServerRow>();
        while (await reader.ReadAsync(token)) servers.Add(ReadServer(reader));
        return servers;
    }

    internal async Task<McpServerRow?> GetServerAsync(Guid id, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        return await GetServerAsync(connection, null, id, token);
    }

    private static async Task<McpServerRow?> GetServerAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid id, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT {ServerColumns} {ServerFrom} WHERE s.id=@id AND s.retired_at IS NULL",
            connection, transaction);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadServer(reader) : null;
    }

    internal async Task<McpServerConfig?> GetConfigAsync(Guid id, CancellationToken token) =>
        await FindConfigAsync("s.id=@key", id, token);

    internal async Task<McpServerConfig?> FindConfigByNameAsync(string name, CancellationToken token) =>
        await FindConfigAsync("s.name=@key", name, token);

    private async Task<McpServerConfig?> FindConfigAsync(string predicate, object key, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var command = new NpgsqlCommand($"SELECT {ConfigColumns} FROM mcp_servers s WHERE {predicate} AND s.retired_at IS NULL", connection);
        command.Parameters.AddWithValue("key", key);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadConfig(reader) : null;
    }

    private static McpServerConfig ReadConfig(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetString(2), new Uri(reader.GetString(3)),
        reader.GetString(4), reader.GetString(5), reader.GetBoolean(6), reader.GetBoolean(7), reader.GetBoolean(8),
        reader.GetInt32(9), reader.GetInt32(10), reader.GetInt32(11), reader.IsDBNull(12) ? null : reader.GetString(12),
        reader.GetInt64(13), reader.GetInt64(14), reader.GetBoolean(1), reader.GetBoolean(15));

    private static McpServerRow ReadServer(NpgsqlDataReader reader)
    {
        var config = ReadConfig(reader);
        JsonElement? info = reader.IsDBNull(16) ? null : JsonSerializer.Deserialize<JsonElement>(reader.GetString(16));
        return new(config, info, reader.IsDBNull(17) ? null : reader.GetString(17), reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetString(19), reader.IsDBNull(20) ? null : reader.GetDateTime(20),
            reader.GetDateTime(21), reader.GetDateTime(22),
            new(reader.GetBoolean(23), reader.GetFieldValue<string[]>(24), reader.GetBoolean(25),
                reader.IsDBNull(35) ? null : reader.GetString(35), reader.IsDBNull(36) ? null : reader.GetString(36),
                reader.IsDBNull(37) ? null : reader.GetDateTime(37)),
            reader.GetInt32(26), reader.GetInt32(27), reader.GetInt32(28), reader.GetBoolean(29),
            McpServerFeatures.FromJson(reader.IsDBNull(30) ? null : reader.GetString(30)), reader.GetInt32(31),
            reader.IsDBNull(32) ? null : new(reader.GetInt32(32), reader.GetInt32(33), reader.GetBoolean(34)), reader.GetBoolean(38),
            reader.GetInt32(39));
    }

    /// <param name="createdBy">Attribution only; the row outlives this account (spec 9.4).</param>
    internal async Task<McpServerRow> CreateServerAsync(Guid createdBy, McpServerInput input, CancellationToken token)
    {
        if (input.Name is null || input.Url is null) throw Invalid(input.Name is null ? "name" : "url", "name and url are required.");
        var settings = Validate(input, null);
        var id = Guid.NewGuid();
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegistryAsync(connection, transaction, token);
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM mcp_servers WHERE retired_at IS NULL", connection, transaction))
        {
            if ((long)(await count.ExecuteScalarAsync(token))! >= MaxServers)
                throw McpException.InvalidField("name", $"At most {MaxServers} MCP servers can be configured.");
        }
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO mcp_servers(id, created_by_user_id, name, url, transport, auth_kind, allow_private_network, trust_annotations,
                default_enabled, enabled, connect_timeout_seconds, call_timeout_seconds, result_model_bytes, offer_prompts, credential_mode)
            VALUES(@id, @created_by, @name, @url, @transport, @auth, @private, @trust, @default, @enabled, @connect, @call, @result, @prompts, @mode)
            ON CONFLICT (name) WHERE retired_at IS NULL DO NOTHING
            """, connection, transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("created_by", createdBy);
            AddSettings(insert, settings);
            if (await insert.ExecuteNonQueryAsync(token) == 0)
                throw new McpException("name_conflict", $"An MCP server named '{settings.Name}' already exists.");
        }
        await ApplyCredentialAsync(connection, transaction, id, settings.AuthKind, settings.PerAccount, input.Credential, token);
        var row = (await GetServerAsync(connection, transaction, id, token))!;
        await transaction.CommitAsync(token);
        return row;
    }

    /// <summary>
    /// One edit, one revision. Changing whose credential the server uses is part of it (docs/mcp.md#per-account-credentials):
    /// to per-account, the shared static credential and the shared sign-in are deleted (a pre-registered OAuth client
    /// stays: it identifies Harness, not a person); to shared, every account's own credential is deleted. While the
    /// server is per-account, a new address, authentication kind or OAuth client deletes them too: a personal credential
    /// is only ever sent where, and as what, its owner entered it for.
    /// </summary>
    /// <returns>The updated server, or null when it does not exist.</returns>
    internal async Task<McpServerRow?> UpdateServerAsync(Guid id, long expectedRevision, McpServerInput input, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var lockRow = new NpgsqlCommand("SELECT revision FROM mcp_servers WHERE id=@id AND retired_at IS NULL FOR UPDATE",
            connection, transaction))
        {
            lockRow.Parameters.AddWithValue("id", id);
            if (await lockRow.ExecuteScalarAsync(token) is not long revision) return null;
            if (revision != expectedRevision)
                throw new McpException("revision_conflict", "The MCP server changed. Reload it before saving.");
        }
        var current = (await GetServerAsync(connection, transaction, id, token))!;
        if (input.Name is not null && input.Name != current.Config.Name)
            throw McpException.InvalidField("name",
                "A server's name is its tool prefix and cannot change. Add a new server with the new name and delete this one.");
        var settings = Validate(input, current);
        // Tokens are issued for the server's URL (the RFC 8707 resource): a new URL needs a new sign-in.
        var signsOut = settings.AuthKind == McpAuthKinds.OAuth && settings.Url != current.Config.Url;
        var modeChanges = settings.PerAccount != current.Config.PerAccount;
        var credentialChanges = signsOut || modeChanges || settings.AuthKind != current.Config.AuthKind
            || (input.Credential?.Action ?? "keep") != "keep" || settings.PerAccount && settings.Url != current.Config.Url;
        await using (var update = new NpgsqlCommand("""
            UPDATE mcp_servers SET url=@url, transport=@transport, auth_kind=@auth, allow_private_network=@private,
                trust_annotations=@trust, default_enabled=@default, enabled=@enabled, connect_timeout_seconds=@connect,
                call_timeout_seconds=@call, result_model_bytes=@result, offer_prompts=@prompts, credential_mode=@mode, revision=revision+1,
                credential_generation=credential_generation + CASE WHEN @credential_changes THEN 1 ELSE 0 END,
                updated_at=clock_timestamp(),
                last_status=CASE WHEN url<>@url OR auth_kind<>@auth OR transport<>@transport OR credential_mode<>@mode THEN 'unknown' ELSE last_status END,
                last_error=CASE WHEN url<>@url OR auth_kind<>@auth OR transport<>@transport OR credential_mode<>@mode THEN NULL ELSE last_error END,
                protocol_era=CASE WHEN url<>@url OR transport<>@transport THEN NULL ELSE protocol_era END
            WHERE id=@id
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("credential_changes", credentialChanges);
            AddSettings(update, settings);
            await update.ExecuteNonQueryAsync(token);
        }
        await ApplyCredentialAsync(connection, transaction, id, settings.AuthKind, settings.PerAccount, input.Credential, token);
        // To per-account, the shared sign-in goes with the shared static credential (deleted above); the client stays.
        if (signsOut || modeChanges && settings.PerAccount && settings.AuthKind == McpAuthKinds.OAuth)
            await ReplaceOAuthTokensAsync(connection, transaction, id, null, null, token);
        if (current.Config.PerAccount && credentialChanges) await ClearAccountCredentialsAsync(connection, transaction, id, token);
        var row = (await GetServerAsync(connection, transaction, id, token))!;
        await transaction.CommitAsync(token);
        return row;
    }

    /// <summary>
    /// Fences a server for every owner in one transaction and leaves its tombstone (spec 9.4): the credential,
    /// flows and configuration go; no new selection, session or dispatch can reach it, because its tools are gone
    /// from the catalog and the row reads as removed. Private selections, elicitations, run snapshots and receipts
    /// are untouched, so there is no per-owner cleanup to resume: nothing here cascades, and a crash leaves either
    /// the whole fence or nothing. The caller closes the live sessions.
    /// </summary>
    /// <returns>True when removed, false on a revision conflict, null when absent.</returns>
    internal async Task<bool?> RetireServerAsync(Guid id, long? expectedRevision, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegistryAsync(connection, transaction, token);
        await using (var lockRow = new NpgsqlCommand("SELECT revision FROM mcp_servers WHERE id=@id AND retired_at IS NULL FOR UPDATE",
            connection, transaction))
        {
            lockRow.Parameters.AddWithValue("id", id);
            if (await lockRow.ExecuteScalarAsync(token) is not long revision) return null;
            if (expectedRevision is { } expected && revision != expected) return false;
        }
        await using var retire = new NpgsqlCommand($"""
            DELETE FROM mcp_credentials WHERE server_id=@id;
            SELECT harness_mcp_clear_account_credentials(@id);
            DELETE FROM mcp_oauth_flows WHERE server_id=@id;
            UPDATE mcp_server_tools SET removed_at=COALESCE(removed_at, clock_timestamp()), default_enabled=FALSE,
                pending_definition=NULL, pending_sha256=NULL
            WHERE server_id=@id;
            UPDATE mcp_server_prompts SET removed_at=COALESCE(removed_at, clock_timestamp()) WHERE server_id=@id;
            UPDATE mcp_servers SET retired_at=clock_timestamp(), enabled=FALSE, default_enabled=FALSE, url='{RetiredUrl}', auth_kind='none',
                credential_mode='shared',
                allow_private_network=FALSE, trust_annotations=FALSE, server_info=NULL, instructions=NULL, protocol_era=NULL,
                last_status='unknown', last_error=NULL, last_checked_at=NULL, capabilities=NULL, resource_count=NULL,
                resource_template_count=NULL, resource_counts_complete=FALSE, revision=revision+1,
                credential_generation=credential_generation+1, updated_at=clock_timestamp()
            WHERE id=@id;
            """, connection, transaction);
        retire.Parameters.AddWithValue("id", id);
        await retire.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return true;
    }

    // A retired row keeps its name for receipts; its address, which can carry a secret in its query, does not stay.
    private const string RetiredUrl = "https://retired.invalid/";

    private sealed record ServerSettings(string Name, Uri Url, string Transport, string AuthKind, bool AllowPrivateNetwork,
        bool TrustAnnotations, bool DefaultEnabled, int ConnectTimeoutSeconds, int CallTimeoutSeconds, int ResultModelBytes,
        bool OfferPrompts, bool Enabled, bool PerAccount);

    private static ServerSettings Validate(McpServerInput input, McpServerRow? currentRow)
    {
        var current = currentRow?.Config;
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
        if (call is < 1 or > McpConnectionManager.MaxCallTimeoutSeconds)
            throw Invalid("callTimeoutSeconds", $"callTimeoutSeconds must be 1-{McpConnectionManager.MaxCallTimeoutSeconds}.");
        if (result is < 1024 or > 262_144) throw Invalid("resultModelBytes", "resultModelBytes must be 1024-262144.");
        var mode = input.CredentialMode ?? (current?.PerAccount == true ? McpCredentialModes.PerAccount : McpCredentialModes.Shared);
        if (!McpCredentialModes.All.Contains(mode)) throw Invalid("credentialMode", "credentialMode must be shared or per_account.");
        if (mode == McpCredentialModes.PerAccount && auth == McpAuthKinds.None)
            throw Invalid("credentialMode", "A per-account server needs authKind headers, bearer or oauth: with authKind none there is no credential for an account to enter.");
        return new(name, url, transport, auth, allowPrivate, input.TrustAnnotations ?? current?.TrustAnnotations ?? false,
            input.DefaultEnabled ?? current?.DefaultEnabled ?? false, connect, call, result,
            input.OfferPrompts ?? currentRow?.OfferPrompts ?? true, input.Enabled ?? current?.Enabled ?? true,
            mode == McpCredentialModes.PerAccount);
    }

    /// <summary>https anywhere; plain http only with the private-network allowance (the guard then admits only private addresses).</summary>
    internal static Uri ParseUrl(string text, bool allowPrivateNetwork)
    {
        // The stored form is the normalized one, which escaping can lengthen.
        if (text.Length > 2048 || !Uri.TryCreate(text, UriKind.Absolute, out var url) || url.AbsoluteUri.Length > 2048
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
        command.Parameters.AddWithValue("prompts", settings.OfferPrompts);
        command.Parameters.AddWithValue("enabled", settings.Enabled);
        command.Parameters.AddWithValue("mode", settings.PerAccount ? McpCredentialModes.PerAccount : McpCredentialModes.Shared);
    }

    // One writer of instance-wide registry facts at a time: the server limit and the name indexes span every server.
    private static async Task LockRegistryAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('mcp-registry', 0))", connection, transaction);
        await command.ExecuteNonQueryAsync(token);
    }

    private static McpException Invalid(string field, string message) => McpException.InvalidField(field, message, "invalid_server");

    // --- Credentials ---------------------------------------------------------------------

    private static string CredentialData(Guid serverId, string kind) => $"harness:mcp-credential:v1:{serverId:D}:{kind}";

    private async Task ApplyCredentialAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid serverId,
        string authKind, bool perAccount, McpCredentialInput? input, CancellationToken token)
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
            await ApplyOAuthClientAsync(connection, transaction, serverId, action, input, token);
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
        // A per-account server holds no shared static credential, so none can ever stand in for an account's own.
        if (perAccount)
        {
            if (action != "keep")
                throw McpException.InvalidField("credential.action",
                    "A per-account server takes no shared credential: each account enters its own in Account → MCP servers.");
            await DeleteCredentialAsync(connection, transaction, serverId, "static", token);
            return;
        }
        if (action == "remove")
        {
            await DeleteCredentialAsync(connection, transaction, serverId, "static", token);
            return;
        }
        if (action == "keep") return;
        var credential = ValidateStatic(authKind, input!.Headers, input.Token, "credential.");
        var ciphertext = Encrypt(CredentialData(serverId, "static"), credential.Serialize(),
            () => McpException.InvalidField("credential", "The credential is too large."));
        await using var upsert = new NpgsqlCommand("""
            INSERT INTO mcp_credentials(server_id, kind, ciphertext, header_names, has_token)
            VALUES(@server, 'static', @ciphertext, @names, @token)
            ON CONFLICT (server_id, kind) DO UPDATE SET ciphertext=EXCLUDED.ciphertext, header_names=EXCLUDED.header_names,
                has_token=EXCLUDED.has_token, updated_at=clock_timestamp()
            """, connection, transaction);
        upsert.Parameters.AddWithValue("server", serverId);
        upsert.Parameters.AddWithValue("ciphertext", ciphertext);
        upsert.Parameters.AddWithValue("names", credential.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        upsert.Parameters.AddWithValue("token", credential.Token is not null);
        await upsert.ExecuteNonQueryAsync(token);
    }

    // A static credential's rules, for the shared one and for an account's own; fields are named under prefix.
    private static McpStaticCredential ValidateStatic(string authKind, IReadOnlyDictionary<string, string>? supplied, string? token,
        string prefix)
    {
        var headers = supplied ?? new Dictionary<string, string>();
        if (McpStaticCredential.ValidateHeaders(headers) is { } error) throw McpException.InvalidField(prefix + "headers", error);
        if (authKind == McpAuthKinds.Bearer)
        {
            if (!McpStaticCredential.ValidToken(token))
                throw McpException.InvalidField(prefix + "token",
                    $"A bearer server needs a token of 1-{McpStaticCredential.MaxTokenLength} printable ASCII characters without spaces.");
            if (headers.Keys.Any(name => name.Equals("authorization", StringComparison.OrdinalIgnoreCase)))
                throw McpException.InvalidField(prefix + "headers", "A bearer server sends its token as the Authorization header; do not add another.");
        }
        else
        {
            if (token is not null) throw McpException.InvalidField(prefix + "token", "Use authKind bearer for a token.");
            if (headers.Count == 0) throw McpException.InvalidField(prefix + "headers", "authKind headers needs at least one header.");
        }
        return new McpStaticCredential(new Dictionary<string, string>(headers, StringComparer.Ordinal), token);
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

    // The pre-registered client. Replacing or removing it signs out: tokens and the client
    // registration they carry belong to the previous client.
    private async Task ApplyOAuthClientAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid serverId,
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
        await WriteOAuthAsync(connection, transaction, serverId, new(new(input.ClientId!, input.ClientSecret), null), token);
    }

    private async Task WriteOAuthAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid serverId,
        McpOAuthCredential credential, CancellationToken token)
    {
        if (credential.Client is null && credential.Tokens is null)
        {
            await DeleteCredentialAsync(connection, transaction, serverId, "oauth", token);
            return;
        }
        var ciphertext = Encrypt(CredentialData(serverId, "oauth"), credential.Serialize(),
            () => new McpException("invalid_credential", "The OAuth credential is too large to store."));
        await using var upsert = new NpgsqlCommand("""
            INSERT INTO mcp_credentials(server_id, kind, ciphertext, has_token, oauth_client, oauth_issuer, oauth_scope,
                oauth_expires_at)
            VALUES(@server, 'oauth', @ciphertext, @tokens, @client, @issuer, @scope, @expires)
            ON CONFLICT (server_id, kind) DO UPDATE SET ciphertext=EXCLUDED.ciphertext, has_token=EXCLUDED.has_token,
                oauth_client=EXCLUDED.oauth_client, oauth_issuer=EXCLUDED.oauth_issuer, oauth_scope=EXCLUDED.oauth_scope,
                oauth_expires_at=EXCLUDED.oauth_expires_at, updated_at=clock_timestamp()
            """, connection, transaction);
        upsert.Parameters.AddWithValue("server", serverId);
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

    /// <summary>A server's OAuth credential with its version (the stored ciphertext) and generation, or null when none is stored.</summary>
    internal sealed record OAuthSnapshot(McpOAuthCredential Credential, byte[] Version, long Generation);

    /// <param name="owner">The account whose own sign-in is read (a per-account server), or null for the shared credential.</param>
    public async Task<OAuthSnapshot?> ReadOAuthAsync(Guid serverId, Guid? owner, CancellationToken token)
    {
        if (owner is { } account) return await ReadAccountOAuthAsync(serverId, account, token);
        byte[] ciphertext;
        long generation;
        await using (var connection = await SystemDb.OpenAsync(connectionString, token))
        {
            await using var command = new NpgsqlCommand("""
                SELECT c.ciphertext, s.credential_generation FROM mcp_credentials c JOIN mcp_servers s ON s.id=c.server_id
                WHERE c.server_id=@server AND c.kind='oauth'
                """, connection);
            command.Parameters.AddWithValue("server", serverId);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            (ciphertext, generation) = (reader.GetFieldValue<byte[]>(0), reader.GetInt64(1));
        }
        return new(DecryptOAuth(serverId, ciphertext), ciphertext, generation);
    }

    private McpOAuthCredential DecryptOAuth(Guid serverId, byte[] ciphertext) => Decrypt(CredentialData(serverId, "oauth"), ciphertext,
        "The saved OAuth credential was encrypted with a different credential key. An Administrator can sign in again (and re-enter a pre-registered client) in Settings → MCP servers.",
        "The saved OAuth credential could not be decrypted. An Administrator can sign in again in Settings → MCP servers.", McpOAuthCredential.Deserialize);

    /// <summary>
    /// Why MCP credentials cannot be saved or used now, or null when the credential key loads. A
    /// configured key path is not enough: in Kubernetes the path is always set while its Secret is
    /// optional. The reason names the setting, never key material.
    /// </summary>
    internal string? CredentialStorageUnavailable() => protector.Available(out var reason) ? null
        : McpText.Line($"MCP credentials cannot be saved or used. {reason?.TrimEnd('.')}. See docs/configuration.md.", 500);

    // The plaintext is zeroed once encrypted; a credential over the stored bound is refused with tooLarge.
    private byte[] Encrypt(string data, byte[] plaintext, Func<McpException> tooLarge)
    {
        try
        {
            if (CredentialStorageUnavailable() is { } unavailable) throw new McpException("credential_storage_unavailable", unavailable);
            if (plaintext.Length > McpStaticCredential.MaxPlaintextBytes) throw tooLarge();
            return protector.Protect(plaintext, data);
        }
        catch (CredentialProtectionException failure) { throw StorageUnavailable(failure); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    // A key change or damaged ciphertext is an invalid credential an Administrator re-enters; the plaintext is zeroed after reading.
    private T Decrypt<T>(string data, byte[] ciphertext, string keyChanged, string unreadable, Func<byte[], T> read)
    {
        byte[] plaintext;
        try { plaintext = protector.Unprotect(ciphertext, data, McpStaticCredential.MaxPlaintextBytes); }
        catch (CredentialProtectionException failure) when (failure.Failure != CredentialProtectionFailure.Unavailable)
        {
            throw new McpException("invalid_credential", failure.Failure == CredentialProtectionFailure.KeyChanged ? keyChanged : unreadable);
        }
        catch (CredentialProtectionException failure) { throw StorageUnavailable(failure); }
        try { return read(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    /// <summary>
    /// A refresh's result, or an invalidation of what it could not refresh (null deletes the tokens), keeping the
    /// pre-registered client. Only while the credential is still <paramref name="generation"/> and, with
    /// <paramref name="expected"/>, still that version: two owners' connections cannot both store a rotation, and
    /// a refresh that outlives a sign-in cannot overwrite it. The generation does not advance. False when it changed.
    /// </summary>
    public async Task<bool> ReplaceOAuthTokensAsync(Guid serverId, Guid? owner, long generation, byte[]? expected, McpOAuthTokens? tokens,
        CancellationToken token)
    {
        if (owner is { } account) return await ReplaceAccountOAuthTokensAsync(serverId, account, generation, expected, tokens, token);
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await LockOAuthServerAsync(connection, transaction, serverId, token) is not { } server || server.Generation != generation) return false;
        var replaced = await ReplaceOAuthTokensAsync(connection, transaction, serverId, expected, tokens, token);
        await transaction.CommitAsync(token);
        return replaced;
    }

    /// <summary>
    /// A completed browser sign-in's tokens: a new credential generation, only while the server is still the
    /// configuration and generation the sign-in started under and <paramref name="initiator"/> is still an active
    /// Administrator (spec 9.3). Null when any of that changed, and nothing is stored.
    /// </summary>
    public async Task<long?> InstallSignInAsync(Guid serverId, Guid? owner, long revision, long generation, Guid initiator, McpOAuthTokens tokens,
        CancellationToken token)
    {
        if (owner is { } account)
            return account == initiator ? await InstallAccountSignInAsync(serverId, account, revision, generation, tokens, token) : null;
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var authority = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@user AND state='active' AND role=@role FOR SHARE", connection, transaction))
        {
            authority.Parameters.AddWithValue("user", initiator);
            authority.Parameters.AddWithValue("role", AccountRoles.Administrator);
            if (await authority.ExecuteScalarAsync(token) is null) return null;
        }
        if (await LockOAuthServerAsync(connection, transaction, serverId, token) != (revision, generation)) return null;
        await ReplaceOAuthTokensAsync(connection, transaction, serverId, null, tokens, token);
        await using var advance = new NpgsqlCommand("""
            UPDATE mcp_servers SET credential_generation=credential_generation+1, updated_at=clock_timestamp()
            WHERE id=@server RETURNING credential_generation
            """, connection, transaction);
        advance.Parameters.AddWithValue("server", serverId);
        var next = (long)(await advance.ExecuteScalarAsync(token))!;
        await transaction.CommitAsync(token);
        return next;
    }

    /// <summary>Sign-out: deletes the tokens and advances the generation, unless the server is no longer oauth.</summary>
    internal async Task SignOutAsync(Guid serverId, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await LockOAuthServerAsync(connection, transaction, serverId, token) is null) return;
        await ReplaceOAuthTokensAsync(connection, transaction, serverId, null, null, token);
        await using var advance = new NpgsqlCommand(
            "UPDATE mcp_servers SET credential_generation=credential_generation+1, updated_at=clock_timestamp() WHERE id=@server",
            connection, transaction);
        advance.Parameters.AddWithValue("server", serverId);
        await advance.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
    }

    // The configuration a token write depends on, held still until commit; null unless a present oauth server with a
    // shared credential (a per-account server stores no shared tokens).
    // Credential writes all come through here or an update holding the row, so a generation read here is current.
    private static async Task<(long Revision, long Generation)?> LockOAuthServerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid serverId, CancellationToken token)
    {
        await using var server = new NpgsqlCommand(
            "SELECT revision, credential_generation FROM mcp_servers WHERE id=@server AND auth_kind='oauth' AND credential_mode='shared' AND retired_at IS NULL FOR NO KEY UPDATE",
            connection, transaction);
        server.Parameters.AddWithValue("server", serverId);
        await using var reader = await server.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? (reader.GetInt64(0), reader.GetInt64(1)) : null;
    }

    private async Task<bool> ReplaceOAuthTokensAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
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
        await WriteOAuthAsync(connection, transaction, serverId, new(client, tokens), token);
        return true;
    }

    /// <summary>The decrypted static credential, or null when none is stored.</summary>
    internal async Task<McpStaticCredential?> ReadCredentialAsync(Guid serverId, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var command = new NpgsqlCommand(
            "SELECT ciphertext FROM mcp_credentials WHERE server_id=@server AND kind='static'", connection);
        command.Parameters.AddWithValue("server", serverId);
        return await command.ExecuteScalarAsync(token) is byte[] ciphertext
            ? Decrypt(CredentialData(serverId, "static"), ciphertext,
                "The saved MCP credential was encrypted with a different credential key. An Administrator can enter it again in Settings → MCP servers.",
                "The saved MCP credential could not be decrypted. An Administrator can enter it again in Settings → MCP servers.", McpStaticCredential.Deserialize)
            : null;
    }

    private static McpException StorageUnavailable(CredentialProtectionException failure) => new("credential_storage_unavailable",
        $"MCP credential storage is unavailable: {failure.Detail} See docs/configuration.md.");

    // --- Per-account credentials (docs/mcp.md#per-account-credentials) ----------------------
    // Every statement here runs in the account's own transaction, so row-level security holds each to its own rows.

    private static string AccountCredentialData(Guid serverId, Guid owner, string kind) =>
        $"harness:mcp-account-credential:v1:{serverId:D}:{owner:D}:{kind}";

    private const string AccountKeyChanged =
        "Your saved credential for this MCP server was encrypted with a different credential key. Enter it again in Account → MCP servers.";
    private const string AccountUnreadable =
        "Your saved credential for this MCP server could not be decrypted. Enter it again in Account → MCP servers.";

    private const string AccountSummaryColumns =
        "server_id, kind, header_names, has_token, oauth_issuer, oauth_scope, oauth_expires_at, updated_at, advertised::text, advertised_at";

    private static McpAccountCredentialSummary ReadAccountSummary(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetString(1),
        reader.GetFieldValue<string[]>(2), reader.GetBoolean(3), reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetDateTime(6), reader.GetDateTime(7),
        McpAccountListing.Parse(reader.IsDBNull(8) ? null : reader.GetString(8)), reader.IsDBNull(9) ? null : reader.GetDateTime(9));

    /// <summary>The account's own credentials by server: presence and display facts, never a value.</summary>
    internal async Task<IReadOnlyDictionary<Guid, McpAccountCredentialSummary>> ListAccountCredentialsAsync(Guid owner, CancellationToken token)
    {
        await using var ownerDb = await ScopeAsync(owner, token);
        return await ListAccountCredentialsAsync(ownerDb.Connection, ownerDb.Transaction, owner, token);
    }

    internal static async Task<IReadOnlyDictionary<Guid, McpAccountCredentialSummary>> ListAccountCredentialsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid owner, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {AccountSummaryColumns} FROM mcp_account_credentials WHERE owner_user_id=@owner", connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(token);
        var credentials = new Dictionary<Guid, McpAccountCredentialSummary>();
        while (await reader.ReadAsync(token)) credentials[reader.GetGuid(0)] = ReadAccountSummary(reader);
        return credentials;
    }

    // The present per-account server an account's credential write depends on, held still until commit (a server edit
    // takes the row exclusively and then clears the credentials); null when it is absent, removed or shared.
    private static async Task<(string Name, string AuthKind, long Revision)?> LockAccountServerAsync(OwnerTransaction ownerDb, Guid serverId,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT name, auth_kind, revision FROM mcp_servers
            WHERE id=@server AND credential_mode='per_account' AND retired_at IS NULL FOR SHARE
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("server", serverId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? (reader.GetString(0), reader.GetString(1), reader.GetInt64(2)) : null;
    }

    private static McpException NotPerAccount() =>
        new("server_not_found", "No MCP server with per-account credentials has this id.");

    /// <summary>
    /// Saves the account's own static credential (headers or bearer token) for a per-account server, replacing any before
    /// it, only while the server is still the revision the account saw when it entered the credential
    /// (<paramref name="expectedRevision"/>). A save that waited behind an Administrator's edit reads the edited row
    /// here and is refused: a new address deletes every account's credential, and one typed for the old address must
    /// not be stored for the new one.
    /// </summary>
    internal async Task<McpAccountCredentialSummary> SaveAccountCredentialAsync(Guid owner, Guid serverId, long expectedRevision,
        IReadOnlyDictionary<string, string>? headers, string? bearer, CancellationToken token)
    {
        await using var ownerDb = await BeginAsync(owner, token);
        var server = await LockAccountServerAsync(ownerDb, serverId, token) ?? throw NotPerAccount();
        if (server.Revision != expectedRevision)
            throw new McpException("revision_conflict",
                $"An Administrator changed MCP server '{server.Name}' while you were entering your credential, so nothing was saved. Reload, check it is still the service you mean, and enter it again.");
        if (server.AuthKind == McpAuthKinds.OAuth)
            throw new McpException("not_static", $"MCP server '{server.Name}' uses OAuth: sign in instead of entering a token.");
        var credential = ValidateStatic(server.AuthKind, headers, bearer, "");
        var ciphertext = Encrypt(AccountCredentialData(serverId, owner, "static"), credential.Serialize(),
            () => McpException.InvalidField("headers", "The credential is too large."));
        await using var upsert = new NpgsqlCommand($"""
            INSERT INTO mcp_account_credentials(server_id, owner_user_id, kind, ciphertext, header_names, has_token)
            VALUES(@server, @owner, 'static', @ciphertext, @names, @token)
            ON CONFLICT (server_id, owner_user_id) DO UPDATE SET kind='static', ciphertext=EXCLUDED.ciphertext,
                header_names=EXCLUDED.header_names, has_token=EXCLUDED.has_token, oauth_issuer=NULL, oauth_scope=NULL,
                oauth_expires_at=NULL, generation=nextval('mcp_account_credential_generations'), updated_at=clock_timestamp(),
                advertised=NULL, advertised_at=NULL
            RETURNING {AccountSummaryColumns}
            """, ownerDb.Connection, ownerDb.Transaction);
        upsert.Parameters.AddWithValue("server", serverId);
        upsert.Parameters.AddWithValue("owner", owner);
        upsert.Parameters.AddWithValue("ciphertext", ciphertext);
        upsert.Parameters.AddWithValue("names", credential.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        upsert.Parameters.AddWithValue("token", credential.Token is not null);
        McpAccountCredentialSummary saved;
        await using (var reader = await upsert.ExecuteReaderAsync(token))
        {
            await reader.ReadAsync(token);
            saved = ReadAccountSummary(reader);
        }
        await ownerDb.CommitAsync(token);
        return saved;
    }

    /// <summary>
    /// Records what the account's own session listed, for the credential generation that session was opened with: a
    /// listing of a credential that was replaced meanwhile is dropped. A replaced credential starts with none.
    /// </summary>
    internal async Task RecordAccountListingAsync(Guid serverId, Guid owner, long generation, McpAccountListing listing, CancellationToken token)
    {
        await using var ownerDb = await BeginAsync(owner, token);
        await using var command = new NpgsqlCommand("""
            UPDATE mcp_account_credentials SET advertised=@listing::jsonb, advertised_at=clock_timestamp()
            WHERE server_id=@server AND owner_user_id=@owner AND generation=@generation
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("generation", generation);
        command.Parameters.AddWithValue("listing", listing.Serialize());
        await command.ExecuteNonQueryAsync(token);
        await ownerDb.CommitAsync(token);
    }

    /// <summary>Removes the account's own credential or sign-in for a server. False when it had none.</summary>
    internal async Task<bool> RemoveAccountCredentialAsync(Guid owner, Guid serverId, CancellationToken token)
    {
        await using var ownerDb = await BeginAsync(owner, token);
        await using var command = new NpgsqlCommand(
            "DELETE FROM mcp_account_credentials WHERE server_id=@server AND owner_user_id=@owner", ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("owner", owner);
        var removed = await command.ExecuteNonQueryAsync(token) > 0;
        await ownerDb.CommitAsync(token);
        return removed;
    }

    /// <summary>The account's own decrypted static credential for a per-account server, or null when it has entered none.</summary>
    internal async Task<McpStaticCredential?> ReadAccountCredentialAsync(Guid serverId, Guid owner, CancellationToken token)
    {
        byte[]? ciphertext;
        await using (var ownerDb = await ScopeAsync(owner, token))
        {
            await using var command = new NpgsqlCommand("""
                SELECT a.ciphertext FROM mcp_account_credentials a
                JOIN mcp_servers s ON s.id=a.server_id AND s.credential_mode='per_account' AND s.retired_at IS NULL
                WHERE a.server_id=@server AND a.owner_user_id=@owner AND a.kind='static'
                """, ownerDb.Connection, ownerDb.Transaction);
            command.Parameters.AddWithValue("server", serverId);
            command.Parameters.AddWithValue("owner", owner);
            ciphertext = await command.ExecuteScalarAsync(token) as byte[];
        }
        return ciphertext is null ? null
            : Decrypt(AccountCredentialData(serverId, owner, "static"), ciphertext, AccountKeyChanged, AccountUnreadable, McpStaticCredential.Deserialize);
    }

    /// <summary>The generation of the account's own credential for a server; 0 when it has none.</summary>
    internal async Task<long> AccountGenerationAsync(Guid serverId, Guid owner, CancellationToken token)
    {
        await using var ownerDb = await ScopeAsync(owner, token);
        return await AccountGenerationAsync(ownerDb, serverId, owner, lockRow: false, token);
    }

    private static async Task<long> AccountGenerationAsync(OwnerTransaction ownerDb, Guid serverId, Guid owner, bool lockRow,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT generation FROM mcp_account_credentials WHERE server_id=@server AND owner_user_id=@owner{(lockRow ? " FOR UPDATE" : "")}",
            ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("owner", owner);
        return await command.ExecuteScalarAsync(token) as long? ?? 0;
    }

    // A per-account OAuth server: the instance's pre-registered client (it identifies Harness, not a person) with the
    // account's own tokens. The version and generation are the account row's; an account that has not signed in reads
    // as generation 0 with no tokens. Tokens left in the shared row are never read.
    private async Task<OAuthSnapshot?> ReadAccountOAuthAsync(Guid serverId, Guid owner, CancellationToken token)
    {
        byte[]? shared, own;
        long generation;
        await using (var ownerDb = await ScopeAsync(owner, token))
        {
            await using var command = new NpgsqlCommand("""
                SELECT c.ciphertext, a.ciphertext, COALESCE(a.generation, 0)
                FROM mcp_servers s
                LEFT JOIN mcp_credentials c ON c.server_id=s.id AND c.kind='oauth'
                LEFT JOIN mcp_account_credentials a ON a.server_id=s.id AND a.owner_user_id=@owner AND a.kind='oauth'
                WHERE s.id=@server AND s.credential_mode='per_account' AND s.auth_kind='oauth' AND s.retired_at IS NULL
                """, ownerDb.Connection, ownerDb.Transaction);
            command.Parameters.AddWithValue("server", serverId);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            shared = reader.IsDBNull(0) ? null : reader.GetFieldValue<byte[]>(0);
            own = reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1);
            generation = reader.GetInt64(2);
        }
        var client = shared is null ? null : DecryptOAuth(serverId, shared).Client;
        var tokens = own is null ? null : DecryptAccountOAuth(serverId, owner, own).Tokens;
        return client is null && tokens is null ? null : new(new(client, tokens), own ?? [], generation);
    }

    private McpOAuthCredential DecryptAccountOAuth(Guid serverId, Guid owner, byte[] ciphertext) =>
        Decrypt(AccountCredentialData(serverId, owner, "oauth"), ciphertext, AccountKeyChanged, AccountUnreadable, McpOAuthCredential.Deserialize);

    // A refresh's result or an invalidation (null) of the account's own tokens: only while they are still this
    // generation and, with expected, this version. The generation does not advance.
    private async Task<bool> ReplaceAccountOAuthTokensAsync(Guid serverId, Guid owner, long generation, byte[]? expected,
        McpOAuthTokens? tokens, CancellationToken token)
    {
        await using var ownerDb = await BeginAsync(owner, token);
        if (await LockAccountServerAsync(ownerDb, serverId, token) is not { AuthKind: McpAuthKinds.OAuth }) return false;
        byte[]? current = null;
        long stored = 0;
        await using (var read = new NpgsqlCommand("""
            SELECT ciphertext, generation FROM mcp_account_credentials
            WHERE server_id=@server AND owner_user_id=@owner AND kind='oauth' FOR UPDATE
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            read.Parameters.AddWithValue("server", serverId);
            read.Parameters.AddWithValue("owner", owner);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token)) (current, stored) = (reader.GetFieldValue<byte[]>(0), reader.GetInt64(1));
        }
        if (current is null || stored != generation) return false;
        if (expected is not null && !CryptographicOperations.FixedTimeEquals(current, expected)) return false;
        await WriteAccountOAuthAsync(ownerDb, serverId, owner, tokens, advance: false, token);
        await ownerDb.CommitAsync(token);
        return true;
    }

    // A completed browser sign-in of the account itself: its tokens start that account's next generation, only while the
    // account is active, the server is still the per-account configuration the sign-in started under, and the
    // account's credential is still the generation it started from. Null when any of that changed.
    private async Task<long?> InstallAccountSignInAsync(Guid serverId, Guid owner, long revision, long generation, McpOAuthTokens tokens,
        CancellationToken token)
    {
        await using var ownerDb = await BeginAsync(owner, token);
        await using (var authority = new NpgsqlCommand("SELECT 1 FROM users WHERE id=@user AND state='active' FOR SHARE",
            ownerDb.Connection, ownerDb.Transaction))
        {
            authority.Parameters.AddWithValue("user", owner);
            if (await authority.ExecuteScalarAsync(token) is null) return null;
        }
        if (await LockAccountServerAsync(ownerDb, serverId, token) is not { AuthKind: McpAuthKinds.OAuth } server || server.Revision != revision)
            return null;
        if (await AccountGenerationAsync(ownerDb, serverId, owner, lockRow: true, token) != generation) return null;
        var next = await WriteAccountOAuthAsync(ownerDb, serverId, owner, tokens, advance: true, token);
        await ownerDb.CommitAsync(token);
        return next;
    }

    // Tokens with the client registration they were issued to; without tokens the row goes (an account's row exists
    // exactly while it has a usable credential, which is what offers the server's tools to its runs).
    private async Task<long?> WriteAccountOAuthAsync(OwnerTransaction ownerDb, Guid serverId, Guid owner, McpOAuthTokens? tokens,
        bool advance, CancellationToken token)
    {
        if (tokens is null)
        {
            await using var delete = new NpgsqlCommand(
                "DELETE FROM mcp_account_credentials WHERE server_id=@server AND owner_user_id=@owner", ownerDb.Connection, ownerDb.Transaction);
            delete.Parameters.AddWithValue("server", serverId);
            delete.Parameters.AddWithValue("owner", owner);
            await delete.ExecuteNonQueryAsync(token);
            return null;
        }
        var ciphertext = Encrypt(AccountCredentialData(serverId, owner, "oauth"), new McpOAuthCredential(null, tokens).Serialize(),
            () => new McpException("invalid_credential", "The OAuth credential is too large to store."));
        await using var upsert = new NpgsqlCommand($$"""
            INSERT INTO mcp_account_credentials(server_id, owner_user_id, kind, ciphertext, has_token, oauth_issuer, oauth_scope, oauth_expires_at)
            VALUES(@server, @owner, 'oauth', @ciphertext, TRUE, @issuer, @scope, @expires)
            ON CONFLICT (server_id, owner_user_id) DO UPDATE SET kind='oauth', ciphertext=EXCLUDED.ciphertext, header_names='{}',
                has_token=TRUE, oauth_issuer=EXCLUDED.oauth_issuer, oauth_scope=EXCLUDED.oauth_scope,
                oauth_expires_at=EXCLUDED.oauth_expires_at, updated_at=clock_timestamp()
                {{(advance ? ", generation=nextval('mcp_account_credential_generations'), advertised=NULL, advertised_at=NULL" : "")}}
            RETURNING generation
            """, ownerDb.Connection, ownerDb.Transaction);
        upsert.Parameters.AddWithValue("server", serverId);
        upsert.Parameters.AddWithValue("owner", owner);
        upsert.Parameters.AddWithValue("ciphertext", ciphertext);
        upsert.Parameters.Add("issuer", NpgsqlDbType.Text).Value =
            tokens.AuthorizationServer is { Length: > 0 and <= 2048 } issuer ? issuer : DBNull.Value;
        upsert.Parameters.Add("scope", NpgsqlDbType.Text).Value = tokens.Scope is { Length: > 0 } scope ? TextBounds.Ellipsize(scope, 4096) : DBNull.Value;
        upsert.Parameters.Add("expires", NpgsqlDbType.TimestampTz).Value = tokens.ExpiresAt is { } expires ? expires.UtcDateTime : DBNull.Value;
        return (long)(await upsert.ExecuteScalarAsync(token))!;
    }

    // Every account's credential for a server, on the instance connection (no owner has rights on another's rows).
    private static async Task ClearAccountCredentialsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid serverId,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT harness_mcp_clear_account_credentials(@server)", connection, transaction);
        command.Parameters.AddWithValue("server", serverId);
        await command.ExecuteNonQueryAsync(token);
    }

    // --- Connection state ----------------------------------------------------------------

    /// <summary>What administrative discovery found. No consuming owner's session writes here (spec 9.3).</summary>
    internal async Task RecordConnectionAsync(Guid serverId, long revision, string status, string? error,
        string? protocolEra, JsonElement? serverInfo, string? instructions, bool discovery, CancellationToken token,
        McpServerFeatures? capabilities = null)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var command = new NpgsqlCommand($"""
            UPDATE mcp_servers SET last_status=@status, last_error=@error, last_checked_at=clock_timestamp()
                {(discovery ? ", protocol_era=@era, server_info=@info, instructions=@instructions, capabilities=@capabilities" : "")}
            WHERE id=@server AND revision=@revision
            """, connection);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.Add("error", NpgsqlDbType.Text).Value = error is null ? DBNull.Value : TextBounds.Ellipsize(TextBounds.Repair(error), 2000);
        if (discovery)
        {
            command.Parameters.Add("era", NpgsqlDbType.Text).Value = (object?)protocolEra ?? DBNull.Value;
            command.Parameters.Add("info", NpgsqlDbType.Jsonb).Value = serverInfo is { } info ? info.GetRawText() : DBNull.Value;
            command.Parameters.Add("instructions", NpgsqlDbType.Text).Value = BoundInstructions(instructions) is { } bounded ? bounded : DBNull.Value;
            command.Parameters.Add("capabilities", NpgsqlDbType.Jsonb).Value = (object?)capabilities?.ToJson() ?? DBNull.Value;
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
    /// removed, and model-facing name collisions are refused with a diagnostic. With the server's
    /// <paramref name="features"/>, Harness's resource tools are kept present exactly while it
    /// advertises resources (re-pinned directly when Harness's own definition changes). Only discovery that an
    /// Administrator asked for has <paramref name="approve"/>; automatic discovery holds a new tool back from every
    /// conversation until one does (spec 9.3). A consuming owner's session never reaches this.
    /// </summary>
    internal async Task<ReconcileOutcome> ReconcileToolsAsync(Guid serverId, long revision,
        IReadOnlyList<McpAdvertisedTool> tools, CancellationToken token, McpServerFeatures? features = null, bool approve = true)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegistryAsync(connection, transaction, token);
        string serverName;
        bool trust;
        await using (var lockServer = new NpgsqlCommand(
            "SELECT name, trust_annotations FROM mcp_servers WHERE id=@server AND revision=@revision AND retired_at IS NULL FOR UPDATE",
            connection, transaction))
        {
            lockServer.Parameters.AddWithValue("server", serverId);
            lockServer.Parameters.AddWithValue("revision", revision);
            await using var reader = await lockServer.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                throw new McpException("revision_conflict", "The MCP server changed while its tools were listed; list them again.");
            (serverName, trust) = (reader.GetString(0), reader.GetBoolean(1));
        }
        var existing = new Dictionary<string, (string Pinned, string? Pending, bool Removed)>(StringComparer.Ordinal);
        var resourceTools = new Dictionary<string, (string Pinned, bool Removed)>(StringComparer.Ordinal);
        await using (var select = new NpgsqlCommand(
            "SELECT tool_name, definition_sha256, pending_sha256, removed_at IS NOT NULL, kind FROM mcp_server_tools WHERE server_id=@server",
            connection, transaction))
        {
            select.Parameters.AddWithValue("server", serverId);
            await using var reader = await select.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                if (reader.GetString(4) != "tool") resourceTools[reader.GetString(0)] = (reader.GetString(1), reader.GetBoolean(3));
                else existing[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetBoolean(3));
            }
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
            if (McpResourceTools.IsReserved(tool.Name))
            {
                diagnostics.Add($"Skipped the tool '{tool.Name}': the name is reserved for Harness's resource tools.");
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
            // Listed, so not removed; a pinned definition stays as it was.
            if (!tool.Persistable())
            {
                diagnostics.Add($"The definition of '{TextBounds.BoundDiagnostic(tool.Name, 60)}' contains a NUL character, which cannot be stored; this listing of it is ignored.");
                continue;
            }
            var definition = tool.Definition();
            var sha = McpCanonicalJson.Sha256(definition);
            if (!existing.TryGetValue(tool.Name, out var current))
            {
                await PinAsync(connection, transaction, serverId, serverName, tool, definition, sha, insert: true,
                    readOnly: trust && tool.ReadOnlyHint == true, token, approved: approve);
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
        if (features is not null)
            await SyncResourceToolsAsync(connection, transaction, serverId, serverName, features.Resources, resourceTools, token);
        if (approve)
        {
            await using var approval = new NpgsqlCommand(
                "UPDATE mcp_server_tools SET approved_at=clock_timestamp() WHERE server_id=@server AND approved_at IS NULL AND removed_at IS NULL",
                connection, transaction);
            approval.Parameters.AddWithValue("server", serverId);
            await approval.ExecuteNonQueryAsync(token);
        }
        await ResolveCollisionsAsync(connection, transaction, token);
        await transaction.CommitAsync(token);
        return new(added, changed, removed, diagnostics);
    }

    // Harness owns these definitions, so a changed one is re-pinned directly: an Administrator reviews
    // third-party definitions only. A server that stops advertising resources loses them.
    private static async Task SyncResourceToolsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid serverId, string serverName, bool advertised, Dictionary<string, (string Pinned, bool Removed)> current,
        CancellationToken token)
    {
        if (!advertised)
        {
            await using var remove = new NpgsqlCommand(
                "UPDATE mcp_server_tools SET removed_at=clock_timestamp() WHERE server_id=@server AND kind<>'tool' AND removed_at IS NULL",
                connection, transaction);
            remove.Parameters.AddWithValue("server", serverId);
            await remove.ExecuteNonQueryAsync(token);
            return;
        }
        foreach (var tool in McpResourceTools.Definitions(serverName))
        {
            var definition = tool.Definition();
            var sha = McpCanonicalJson.Sha256(definition);
            var exists = current.TryGetValue(tool.Name, out var row);
            if (!exists || row.Pinned != sha)
                await PinAsync(connection, transaction, serverId, serverName, tool, definition, sha, insert: !exists,
                    readOnly: true, token, derived: McpResourceTools.Advertise(serverName, tool), kind: McpResourceTools.KindOf(tool.Name));
            // A tool that returns claims its name again through the collision check.
            await using var present = new NpgsqlCommand("""
                UPDATE mcp_server_tools SET last_seen_at=clock_timestamp(), removed_at=NULL,
                    schema_error=CASE WHEN removed_at IS NOT NULL THEN COALESCE(schema_error, @marker) ELSE schema_error END
                WHERE server_id=@server AND tool_name=@tool
                """, connection, transaction);
            present.Parameters.AddWithValue("server", serverId);
            present.Parameters.AddWithValue("tool", tool.Name);
            present.Parameters.AddWithValue("marker", CollisionPending);
            await present.ExecuteNonQueryAsync(token);
        }
    }

    // Writes the pinned columns from a definition (a new tool, or an approved pending change)
    // and records its advertised form for run snapshots.
    private static async Task PinAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid serverId,
        string serverName, McpAdvertisedTool tool, JsonObject definition, string sha, bool insert, bool readOnly,
        CancellationToken token, McpAdvertisedDefinition? derived = null, string kind = "tool", bool approved = true)
    {
        var advertised = derived ?? McpAdvertisedDefinition.Derive(serverName, tool);
        var sql = insert
            ? """
              INSERT INTO mcp_server_tools(server_id, tool_name, harness_name, title, description, input_schema,
                  output_schema, annotations, definition_sha256, pinned_definition, read_only, schema_error, token_estimate, kind, approved_at)
              VALUES(@server, @tool, @harness, @title, @description, @input, @output, @annotations, @sha, @pinned,
                  @read_only, @error, @estimate, @kind, CASE WHEN @approved THEN clock_timestamp() END)
              """
            : """
              UPDATE mcp_server_tools SET title=@title, description=@description, input_schema=@input, output_schema=@output,
                  annotations=@annotations, definition_sha256=@sha, pinned_definition=@pinned, pending_definition=NULL, pending_sha256=NULL,
                  schema_error=@error, token_estimate=@estimate, approved_at=CASE WHEN @approved THEN COALESCE(approved_at, clock_timestamp()) ELSE approved_at END
              WHERE server_id=@server AND tool_name=@tool
              """;
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("server", serverId);
            command.Parameters.AddWithValue("approved", approved);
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
            command.Parameters.AddWithValue("kind", kind);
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

    // Among the instance's present tools with a safe schema, the first seen keeps a model-facing name;
    // the others carry a collision diagnostic until it is free again. Losers are marked before
    // winners are cleared so the advertised-name unique index holds after every statement.
    private static async Task ResolveCollisionsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            WITH ranked AS (
                SELECT server_id, tool_name, harness_name,
                    row_number() OVER (PARTITION BY harness_name ORDER BY first_seen_at, server_id, tool_name) AS rank,
                    first_value(tool_name) OVER (PARTITION BY harness_name ORDER BY first_seen_at, server_id, tool_name) AS winner
                FROM mcp_server_tools WHERE removed_at IS NULL AND input_schema IS NOT NULL)
            UPDATE mcp_server_tools t SET schema_error=left('Name collision: ''' || r.harness_name
                || ''' is already the name of MCP tool ''' || r.winner || '''; this tool is not advertised.', 1000)
            FROM ranked r WHERE t.server_id=r.server_id AND t.tool_name=r.tool_name AND r.rank>1;
            WITH ranked AS (
                SELECT server_id, tool_name,
                    row_number() OVER (PARTITION BY harness_name ORDER BY first_seen_at, server_id, tool_name) AS rank
                FROM mcp_server_tools WHERE removed_at IS NULL AND input_schema IS NOT NULL)
            UPDATE mcp_server_tools t SET schema_error=NULL
            FROM ranked r WHERE t.server_id=r.server_id AND t.tool_name=r.tool_name AND r.rank=1 AND t.schema_error IS NOT NULL;
            """, connection, transaction);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <param name="Pinned">The pinned definition as advertised; the other definition fields are what Harness derived.</param>
    /// <param name="Kind"><c>tool</c>, or Harness's <c>resource_read</c>/<c>resource_list</c> (docs/mcp.md#resources).</param>
    /// <param name="Approved">False: automatic discovery found it; no conversation can use it until an Administrator approves it.</param>
    internal sealed record ToolRow(string Name, string HarnessName, string? Title, string Description, JsonElement? InputSchema,
        JsonElement? OutputSchema, JsonElement? Annotations, string DefinitionSha256, JsonElement? PendingDefinition,
        string? PendingSha256, bool DefaultEnabled, bool ReadOnly, string? SchemaError, int? TokenEstimate,
        DateTime FirstSeenAt, DateTime LastSeenAt, DateTime? RemovedAt, JsonElement Pinned, string Kind, bool Approved);

    internal const string ToolColumns = """
        tool_name, harness_name, title, description, input_schema::text, output_schema::text, annotations::text, definition_sha256,
        pending_definition::text, pending_sha256, default_enabled, read_only, schema_error, token_estimate, first_seen_at,
        last_seen_at, removed_at, pinned_definition::text, kind, approved_at IS NOT NULL
        """;

    internal static ToolRow ReadTool(NpgsqlDataReader reader, int offset = 0)
    {
        JsonElement? Json(int index) => reader.IsDBNull(offset + index) ? null : JsonSerializer.Deserialize<JsonElement>(reader.GetString(offset + index));
        string? Text(int index) => reader.IsDBNull(offset + index) ? null : reader.GetString(offset + index);
        return new(reader.GetString(offset), reader.GetString(offset + 1), Text(2), reader.GetString(offset + 3), Json(4), Json(5),
            Json(6), reader.GetString(offset + 7), Json(8), Text(9), reader.GetBoolean(offset + 10), reader.GetBoolean(offset + 11),
            Text(12), reader.IsDBNull(offset + 13) ? null : reader.GetInt32(offset + 13), reader.GetDateTime(offset + 14),
            reader.GetDateTime(offset + 15), reader.IsDBNull(offset + 16) ? null : reader.GetDateTime(offset + 16), Json(17)!.Value,
            reader.GetString(offset + 18), reader.GetBoolean(offset + 19));
    }

    /// <returns>The server's tools (present first, then removed), or null when the server does not exist.</returns>
    internal async Task<IReadOnlyList<ToolRow>?> ListToolsAsync(Guid serverId, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using (var exists = new NpgsqlCommand("SELECT 1 FROM mcp_servers WHERE id=@server AND retired_at IS NULL", connection))
        {
            exists.Parameters.AddWithValue("server", serverId);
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

    internal async Task<ToolRow?> UpdateToolAsync(Guid serverId, string toolName, bool? defaultEnabled, bool? readOnly,
        CancellationToken token)
    {
        if (readOnly is not null && McpResourceTools.IsReserved(toolName))
            throw McpException.InvalidField("readOnly", "Harness's resource tools only read; they are always read-only.");
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var command = new NpgsqlCommand($"""
            UPDATE mcp_server_tools SET default_enabled=COALESCE(@default, default_enabled), read_only=COALESCE(@read_only, read_only)
            WHERE server_id=@server AND tool_name=@tool
              AND EXISTS (SELECT 1 FROM mcp_servers s WHERE s.id=server_id AND s.retired_at IS NULL)
            RETURNING {ToolColumns}
            """, connection);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("tool", toolName);
        command.Parameters.Add("default", NpgsqlDbType.Boolean).Value = (object?)defaultEnabled ?? DBNull.Value;
        command.Parameters.Add("read_only", NpgsqlDbType.Boolean).Value = (object?)readOnly ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? ReadTool(reader) : null;
    }

    /// <summary>
    /// Accepts what an Administrator reviewed: a tool's pending definition becomes the pinned, advertised one for
    /// later runs, or a tool automatic discovery held back becomes available to select.
    /// </summary>
    internal async Task<ToolRow?> ApproveToolAsync(Guid serverId, string toolName, string expectedSha256, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegistryAsync(connection, transaction, token);
        string serverName;
        string? pending;
        string? pendingSha;
        string pinnedSha;
        bool approved;
        await using (var select = new NpgsqlCommand("""
            SELECT s.name, t.pending_definition::text, t.pending_sha256, t.definition_sha256, t.approved_at IS NOT NULL
            FROM mcp_server_tools t JOIN mcp_servers s ON s.id=t.server_id
            WHERE t.server_id=@server AND t.tool_name=@tool AND s.retired_at IS NULL FOR UPDATE OF t
            """, connection, transaction))
        {
            select.Parameters.AddWithValue("server", serverId);
            select.Parameters.AddWithValue("tool", toolName);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            (serverName, pending, pendingSha, pinnedSha, approved) = (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3), reader.GetBoolean(4));
        }
        if (!approved && pendingSha is null)
        {
            if (!string.Equals(pinnedSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new McpException("pending_changed",
                    "The server changed this tool's definition after it was reviewed. Review the new definition before approving it.");
            await using var approve = new NpgsqlCommand(
                "UPDATE mcp_server_tools SET approved_at=clock_timestamp() WHERE server_id=@server AND tool_name=@tool", connection, transaction);
            approve.Parameters.AddWithValue("server", serverId);
            approve.Parameters.AddWithValue("tool", toolName);
            await approve.ExecuteNonQueryAsync(token);
        }
        else
        {
            if (pending is null || pendingSha is null)
                throw new McpException("no_pending_change", "This tool has no pending definition change to approve.");
            // An Administrator approves what they reviewed; a definition that changed again needs a new review.
            if (!string.Equals(pendingSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new McpException("pending_changed",
                    "The server changed this tool's pending definition after it was reviewed. Review the new definition before approving it.");
            using var document = JsonDocument.Parse(pending);
            var tool = McpAdvertisedTool.FromDefinition(document.RootElement);
            await PinAsync(connection, transaction, serverId, serverName, tool, tool.Definition(), pendingSha, insert: false,
                readOnly: false, token);
        }
        await ResolveCollisionsAsync(connection, transaction, token);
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

    // --- Prompts and resource counts ----------------------------------------------------------

    internal const int MaxPromptsPerServer = 200;

    /// <param name="CommandName">The slash command (<c>/&lt;server&gt;-&lt;prompt&gt;</c>), or null when the prompt cannot be offered.</param>
    /// <param name="CommandError">Why the prompt is not offered (an unusable definition or a command-name collision).</param>
    internal sealed record PromptRow(Guid ServerId, string ServerName, string Name, string? Title, string? Description,
        IReadOnlyList<McpPromptArgument> Arguments, string? CommandName, string? CommandError, DateTime FirstSeenAt,
        DateTime LastSeenAt, DateTime? RemovedAt);

    private const string PromptColumns = """
        p.server_id, s.name, p.prompt_name, p.title, p.description, p.arguments::text, p.command_name, p.command_error,
        p.first_seen_at, p.last_seen_at, p.removed_at
        """;

    private static PromptRow ReadPrompt(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
        McpPromptDefinitions.ReadArguments(reader.GetString(5)), reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetDateTime(8), reader.GetDateTime(9),
        reader.IsDBNull(10) ? null : reader.GetDateTime(10));

    /// <summary>
    /// Records a complete prompt listing (or, with null, that the server offers no prompts): listed
    /// prompts are present, others removed, and each gets its command name; two prompts
    /// whose names map to the same command keep it for the first seen, the other gets a diagnostic.
    /// Prompts are not pinned: their text is fetched at every use (docs/mcp.md#prompts).
    /// </summary>
    internal async Task<IReadOnlyList<string>> ReconcilePromptsAsync(Guid serverId, long revision,
        IReadOnlyList<McpAdvertisedPrompt>? prompts, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await LockRegistryAsync(connection, transaction, token);
        string serverName;
        await using (var lockServer = new NpgsqlCommand(
            "SELECT name FROM mcp_servers WHERE id=@server AND revision=@revision AND retired_at IS NULL FOR UPDATE",
            connection, transaction))
        {
            lockServer.Parameters.AddWithValue("server", serverId);
            lockServer.Parameters.AddWithValue("revision", revision);
            serverName = await lockServer.ExecuteScalarAsync(token) as string
                ?? throw new McpException("revision_conflict", "The MCP server changed while its prompts were listed; list them again.");
        }
        var diagnostics = new List<string>();
        var seen = new List<string>();
        foreach (var prompt in prompts ?? [])
        {
            if (!McpPromptDefinitions.ValidName(prompt.Name))
            {
                diagnostics.Add($"Skipped a prompt with an invalid name ('{TextBounds.BoundDiagnostic(prompt.Name, 60)}').");
                continue;
            }
            if (seen.Contains(prompt.Name, StringComparer.Ordinal))
            {
                diagnostics.Add($"The server listed the prompt '{TextBounds.BoundDiagnostic(prompt.Name, 60)}' more than once; the first is used.");
                continue;
            }
            if (seen.Count >= MaxPromptsPerServer)
            {
                diagnostics.Add($"Only the first {MaxPromptsPerServer} prompts are recorded.");
                break;
            }
            seen.Add(prompt.Name);
            var prepared = McpPromptDefinitions.Prepare(serverName, prompt);
            await using var upsert = new NpgsqlCommand("""
                INSERT INTO mcp_server_prompts(server_id, prompt_name, title, description, arguments, command_name, command_error)
                VALUES(@server, @prompt, @title, @description, @arguments, @command, @error)
                ON CONFLICT (server_id, prompt_name) DO UPDATE SET title=EXCLUDED.title, description=EXCLUDED.description,
                    arguments=EXCLUDED.arguments, command_name=EXCLUDED.command_name, command_error=EXCLUDED.command_error,
                    last_seen_at=clock_timestamp(), removed_at=NULL
                """, connection, transaction);
            upsert.Parameters.AddWithValue("server", serverId);
            upsert.Parameters.AddWithValue("prompt", prompt.Name);
            upsert.Parameters.Add("title", NpgsqlDbType.Text).Value = (object?)prepared.Title ?? DBNull.Value;
            upsert.Parameters.Add("description", NpgsqlDbType.Text).Value = (object?)prepared.Description ?? DBNull.Value;
            upsert.Parameters.Add("arguments", NpgsqlDbType.Jsonb).Value = McpPromptDefinitions.WriteArguments(prepared.Arguments);
            upsert.Parameters.Add("command", NpgsqlDbType.Text).Value = (object?)prepared.CommandName ?? DBNull.Value;
            // An offerable prompt first claims its command name provisionally; the collision pass decides.
            upsert.Parameters.AddWithValue("error", prepared.Error ?? CollisionPending);
            await upsert.ExecuteNonQueryAsync(token);
        }
        await using (var remove = new NpgsqlCommand("""
            UPDATE mcp_server_prompts SET removed_at=clock_timestamp()
            WHERE server_id=@server AND removed_at IS NULL AND NOT (prompt_name = ANY(@seen))
            """, connection, transaction))
        {
            remove.Parameters.AddWithValue("server", serverId);
            remove.Parameters.AddWithValue("seen", seen.ToArray());
            await remove.ExecuteNonQueryAsync(token);
        }
        // Losers are marked before winners are cleared so the command-name index holds throughout.
        await using (var collisions = new NpgsqlCommand("""
            WITH ranked AS (
                SELECT server_id, prompt_name, command_name,
                    row_number() OVER (PARTITION BY command_name ORDER BY first_seen_at, server_id, prompt_name) AS rank
                FROM mcp_server_prompts WHERE removed_at IS NULL AND command_name IS NOT NULL)
            UPDATE mcp_server_prompts p SET command_error=left('Command name collision: /' || r.command_name
                || ' is already the command of another MCP prompt; this prompt is not offered.', 1000)
            FROM ranked r WHERE p.server_id=r.server_id AND p.prompt_name=r.prompt_name AND r.rank>1;
            WITH ranked AS (
                SELECT server_id, prompt_name,
                    row_number() OVER (PARTITION BY command_name ORDER BY first_seen_at, server_id, prompt_name) AS rank
                FROM mcp_server_prompts WHERE removed_at IS NULL AND command_name IS NOT NULL)
            UPDATE mcp_server_prompts p SET command_error=NULL
            FROM ranked r WHERE p.server_id=r.server_id AND p.prompt_name=r.prompt_name AND r.rank=1 AND p.command_error IS NOT NULL;
            """, connection, transaction))
            await collisions.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        return diagnostics;
    }

    /// <returns>The server's prompts (present first, then removed), or null when the server does not exist.</returns>
    internal async Task<IReadOnlyList<PromptRow>?> ListPromptsAsync(Guid serverId, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var command = new NpgsqlCommand($"""
            SELECT {PromptColumns} FROM mcp_servers s LEFT JOIN mcp_server_prompts p ON p.server_id=s.id
            WHERE s.id=@server AND s.retired_at IS NULL
            ORDER BY p.removed_at IS NOT NULL, p.command_name NULLS LAST, p.prompt_name
            """, connection);
        command.Parameters.AddWithValue("server", serverId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var prompts = new List<PromptRow>();
        do
        {
            if (!reader.IsDBNull(2)) prompts.Add(ReadPrompt(reader));
        } while (await reader.ReadAsync(token));
        return prompts;
    }

    /// <summary>
    /// The prompts a conversation offers as commands: listed prompts of the servers that are on in
    /// its MCP selection (a subagent child's parent's), that are enabled, advertise prompts and have
    /// <c>offer_prompts</c> on. Rows with a <see cref="PromptRow.CommandError"/> are diagnostics.
    /// </summary>
    internal async Task<IReadOnlyList<(PromptRow Prompt, bool Completions)>> ListConversationPromptsAsync(Guid owner,
        Guid conversationId, CancellationToken token)
    {
        await using var ownerDb = await ScopeAsync(owner, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand($"""
            SELECT {PromptColumns}, COALESCE((s.capabilities->>'completions')::boolean, false), s.credential_mode='per_account',
                (SELECT a.advertised->'prompts'->>p.prompt_name FROM mcp_account_credentials a WHERE a.server_id=s.id AND a.owner_user_id=@owner)
            FROM mcp_conversation_servers cs
            JOIN mcp_servers s ON s.id=cs.server_id AND s.enabled AND s.retired_at IS NULL
            JOIN mcp_server_prompts p ON p.server_id=s.id AND p.removed_at IS NULL
            WHERE cs.conversation_id=harness_mcp_selection_conversation(@conversation) AND cs.owner_user_id=@owner AND cs.enabled
              AND s.offer_prompts AND COALESCE((s.capabilities->>'prompts')::boolean, false)
              -- As for its tools (harness_mcp_run_tools): a per-account server offers its prompts only to an account
              -- that has entered its own credential; without one prompts/get could only be refused.
              AND (s.credential_mode='shared' OR EXISTS(SELECT 1 FROM mcp_account_credentials a
                  WHERE a.server_id=s.id AND a.owner_user_id=@owner))
            ORDER BY p.command_name NULLS LAST, s.name, p.prompt_name
            """, connection);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(token);
        var prompts = new List<(PromptRow, bool)>();
        while (await reader.ReadAsync(token))
        {
            var prompt = ReadPrompt(reader);
            // On a per-account server: only a prompt this account's own credential lists, exactly as the registry has it.
            if (reader.GetBoolean(12) && (reader.IsDBNull(13)
                    || reader.GetString(13) != McpAccountListing.PromptHash(prompt.Title, prompt.Description, prompt.Arguments)))
                continue;
            prompts.Add((prompt, reader.GetBoolean(11)));
        }
        return prompts;
    }

    internal async Task RecordResourceCountsAsync(Guid serverId, long revision, McpResourceCounts? counts,
        CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, token);
        await using var command = new NpgsqlCommand("""
            UPDATE mcp_servers SET resource_count=@resources, resource_template_count=@templates, resource_counts_complete=@complete
            WHERE id=@server AND revision=@revision
            """, connection);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.Add("resources", NpgsqlDbType.Integer).Value = (object?)counts?.Resources ?? DBNull.Value;
        command.Parameters.Add("templates", NpgsqlDbType.Integer).Value = (object?)counts?.Templates ?? DBNull.Value;
        command.Parameters.AddWithValue("complete", counts?.Complete ?? false);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// The server when it is enabled and on in the conversation's MCP selection (a subagent child's
    /// parent's); <c>Found</c> is false when the conversation is not the owner's.
    /// </summary>
    internal async Task<(bool Found, McpServerRow? Server)> GetEnabledServerAsync(Guid owner, Guid conversationId, Guid serverId,
        CancellationToken token)
    {
        await using var ownerDb = await ScopeAsync(owner, token);
        var connection = ownerDb.Connection;
        await using (var command = new NpgsqlCommand("""
            SELECT EXISTS(SELECT 1 FROM mcp_conversation_servers cs
                JOIN mcp_servers s ON s.id=cs.server_id AND s.enabled AND s.retired_at IS NULL
                WHERE cs.conversation_id=harness_mcp_selection_conversation(c.id) AND cs.owner_user_id=c.owner_user_id
                  AND cs.server_id=@server AND cs.enabled)
            FROM conversations c WHERE c.id=@conversation AND c.owner_user_id=@owner
            """, connection))
        {
            command.Parameters.AddWithValue("conversation", conversationId);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("server", serverId);
            switch (await command.ExecuteScalarAsync(token))
            {
                case null: return (false, null);
                case false: return (true, null);
            }
        }
        return (true, await GetServerAsync(connection, ownerDb.Transaction, serverId, token));
    }

    // --- Execution ---------------------------------------------------------------------------

    /// <summary>What a call needs at dispatch: the live server configuration and the tool's current flags.</summary>
    /// <param name="ServerOn">The conversation (a subagent child's parent) has the server on now, whatever the run's snapshot says.</param>
    /// <param name="ToolOn">The same for the tool.</param>
    internal sealed record CallTarget(McpServerConfig Server, string ToolName, bool ReadOnly, bool Present, string Kind,
        bool ServerOn, bool ToolOn);

    // One statement per dispatch: the configuration columns only, joined to the tool's row and the conversation's switches.
    internal async Task<CallTarget?> GetCallTargetAsync(Guid owner, Guid conversationId, Guid serverId, string toolName, CancellationToken token)
    {
        await using var ownerDb = await ScopeAsync(owner, token);
        await using var command = new NpgsqlCommand($"""
            SELECT {ConfigColumns}, t.read_only, t.removed_at IS NULL, t.kind,
                EXISTS(SELECT 1 FROM mcp_conversation_servers cs
                    WHERE cs.conversation_id=harness_mcp_selection_conversation(@conversation) AND cs.server_id=s.id AND cs.enabled),
                EXISTS(SELECT 1 FROM mcp_conversation_tools ct
                    WHERE ct.conversation_id=harness_mcp_selection_conversation(@conversation) AND ct.server_id=s.id
                      AND ct.tool_name=t.tool_name AND ct.enabled)
            FROM mcp_servers s JOIN mcp_server_tools t ON t.server_id=s.id AND t.tool_name=@tool
            WHERE s.id=@server AND s.retired_at IS NULL
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("server", serverId);
        command.Parameters.AddWithValue("tool", toolName);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(ReadConfig(reader), toolName, reader.GetBoolean(16), reader.GetBoolean(17), reader.GetString(18),
                reader.GetBoolean(19), reader.GetBoolean(20)) : null;
    }
}
