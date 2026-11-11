using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Npgsql;

/// <summary>
/// OAuth configuration (docs/mcp.md#oauth, docs/configuration.md#mcp-oauth): the callback URL
/// Harness registers and the optional client ID metadata document (CIMD) URL. The callback is the
/// explicit <c>Mcp:OAuth:RedirectUri</c>, otherwise the managed HTTPS hostname
/// (<see cref="IHttpsAutomation"/>) with <see cref="CallbackPath"/>; without either, sign-in is
/// unavailable. Only the Administrator's browser needs to reach it; the paste-the-address fallback covers a
/// browser that cannot.
/// </summary>
internal sealed class McpOAuthSettings
{
    internal const string RedirectUriSetting = "Mcp:OAuth:RedirectUri";
    internal const string ClientMetadataUrlSetting = "Mcp:OAuth:ClientMetadataUrl";
    internal const string CallbackPath = "/api/mcp/oauth/callback";
    internal const string ClientMetadataPath = "/api/mcp/oauth/client-metadata";
    internal static readonly TimeSpan FlowLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ResolutionLifetime = TimeSpan.FromMinutes(5);

    private readonly Uri? configuredRedirect;
    private readonly IHttpsAutomation? https;
    private readonly object gate = new();
    private (Uri Redirect, DateTimeOffset At)? resolved;

    public McpOAuthSettings(IConfiguration configuration, IHttpsAutomation? https = null)
    {
        this.https = https;
        if (configuration[RedirectUriSetting] is { Length: > 0 } redirect)
            configuredRedirect = Uri.TryCreate(redirect, UriKind.Absolute, out var uri) && IsBrowserUrl(uri)
                && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && redirect.Length <= 2048
                ? uri
                : throw new InvalidOperationException(
                    $"Configuration '{RedirectUriSetting}' must be an absolute https:// URL (or http:// to a loopback host) without credentials or a fragment.");
        if (configuration[ClientMetadataUrlSetting] is { Length: > 0 } metadata)
            ClientMetadataUrl = Uri.TryCreate(metadata, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                && uri.AbsolutePath.Length > 1 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && metadata.Length <= 2048
                ? uri
                : throw new InvalidOperationException(
                    $"Configuration '{ClientMetadataUrlSetting}' must be an absolute https:// URL with a path, without credentials or a fragment.");
    }

    /// <summary>The CIMD URL; null (the default) leaves client identity to pre-registration or dynamic registration.</summary>
    internal Uri? ClientMetadataUrl { get; }

    /// <summary>Where a URL may send a person's browser: https, or http to a loopback host.</summary>
    internal static bool IsBrowserUrl(Uri url) =>
        url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)
        && url.Host.Length > 0;

    /// <summary>The callback URL, or null with the reason sign-in is unavailable.</summary>
    internal async Task<(Uri? Redirect, string? Unavailable)> RedirectAsync(CancellationToken token)
    {
        if (configuredRedirect is not null) return (configuredRedirect, null);
        lock (gate)
            if (resolved is { } cached && DateTimeOffset.UtcNow - cached.At < ResolutionLifetime) return (cached.Redirect, null);
        const string unavailable = "OAuth sign-in needs a callback address: configure Harness's HTTPS hostname in Settings → HTTPS, " +
            "or set " + RedirectUriSetting + " (see docs/configuration.md).";
        if (https is null) return (null, unavailable);
        HttpsAutomationStatus status;
        try { status = await https.GetStatusAsync(token); }
        catch (HttpsAutomationUnavailableException)
        {
            // A transient status failure keeps the last known callback.
            lock (gate) return resolved is { } last ? (last.Redirect, null) : (null, "The HTTPS hostname cannot be read right now; try again.");
        }
        if (!status.Configured || status.Hostname is not { Length: > 0 } hostname) return (null, unavailable);
        var redirect = new Uri($"https://{hostname}{CallbackPath}");
        lock (gate) resolved = (redirect, DateTimeOffset.UtcNow);
        return (redirect, null);
    }
}

/// <summary>
/// Process-wide refresh coordination for an OAuth credential (the shared one, or one account's own on a per-account
/// server): one refresh per server, credential owner and credential
/// generation, whichever connections see the expired token at once, so none spends the same rotating
/// refresh token twice (spec 9.3). The server runs as one replica, so a process-wide lease covers every
/// connection; the store's check on the version that was refreshed backs it. A lease is held from handing out the expired tokens until the refreshed ones are stored, the
/// refresh is given up, or <see cref="LeaseLifetime"/> passes (then it is released and no longer held).
/// </summary>
internal sealed class McpOAuthRefreshGates
{
    internal static readonly TimeSpan DefaultLeaseLifetime = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan LeaseWait = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<(Guid Server, Guid? Owner, long Generation), SemaphoreSlim> gates = new();

    /// <summary>How long a lease is held at most (tests shorten it).</summary>
    internal TimeSpan LeaseLifetime { get; init; } = DefaultLeaseLifetime;

    /// <param name="owner">The account whose own credential it is, or null for the shared one.</param>
    internal async Task<Lease> AcquireAsync(Guid server, Guid? owner, long generation, CancellationToken token)
    {
        // A credential change leaves one idle gate behind; generations change by a person's hand.
        var gate = gates.GetOrAdd((server, owner, generation), _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(LeaseWait, token))
            throw new McpException("connect_failed", "Another connection is still refreshing this server's OAuth tokens; try again shortly.");
        return new Lease(gate, LeaseLifetime);
    }

    internal sealed class Lease : IDisposable
    {
        private readonly SemaphoreSlim gate;
        private readonly Timer expiry;
        private int released;

        internal Lease(SemaphoreSlim gate, TimeSpan lifetime)
        {
            this.gate = gate;
            expiry = new Timer(_ => Dispose(), null, lifetime, Timeout.InfiniteTimeSpan);
        }

        /// <summary>Released by its holder or by its lifetime passing; another connection may hold the gate now.</summary>
        internal bool Released => Volatile.Read(ref released) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            expiry.Dispose();
            gate.Release();
        }
    }
}

/// <summary>
/// The persistence the token cache needs (production: <see cref="McpStore"/>). <c>owner</c> is the account whose own
/// credential is meant on a per-account server, or null for the shared credential; the two never mix.
/// </summary>
internal interface IMcpOAuthCredentialStore
{
    Task<McpStore.OAuthSnapshot?> ReadOAuthAsync(Guid serverId, Guid? owner, CancellationToken token);
    Task<bool> ReplaceOAuthTokensAsync(Guid serverId, Guid? owner, long generation, byte[]? expected, McpOAuthTokens? tokens, CancellationToken token);
    Task<long?> InstallSignInAsync(Guid serverId, Guid? owner, long revision, long generation, Guid initiator, McpOAuthTokens tokens, CancellationToken token);
}

/// <summary>What a browser sign-in's connection must still hold when its tokens are stored.</summary>
internal sealed record McpOAuthSignIn(long Revision, Guid Initiator);

/// <summary>
/// One connection's view of one credential's tokens (the SDK's token cache): the shared credential's, or with
/// <paramref name="owner"/> that account's own on a per-account server, for one credential generation:
/// a change of generation leaves it with nothing to serve. Tokens are served with their lifetime shortened by a
/// small margin so refresh happens before the server rejects them. An expired token is handed out only under the
/// generation's refresh lease; what the SDK then stores replaces the stored tokens only while they are still the
/// version it refreshed, and when the refresh fails (the SDK asks for a browser sign-in) that version is deleted
/// only if it is still stored. A sign-in connection (<paramref name="signIn"/>) first sees only the stored client
/// registration, so the SDK runs the authorization code flow even when valid tokens exist; its tokens start the
/// next generation.
/// </summary>
internal sealed class McpOAuthTokenCache(IMcpOAuthCredentialStore store, McpOAuthRefreshGates gates, Guid server, long generation,
    McpOAuthSignIn? signIn = null, Guid? owner = null) : IMcpTokenCache, IDisposable
{
    private readonly SemaphoreSlim sync = new(1, 1);
    private McpStore.OAuthSnapshot? current;
    private McpOAuthSignIn? pendingSignIn = signIn;
    private long generation = generation;
    private McpOAuthRefreshGates.Lease? lease;
    private byte[]? leaseVersion;

    /// <summary>The credential values this cache last read or stored (redacted from diagnostics).</summary>
    internal IEnumerable<string> Secrets() => Volatile.Read(ref current)?.Credential.Secrets() ?? [];

    internal static bool Expired(McpOAuthTokens tokens, DateTimeOffset now) =>
        tokens.ExpiresIn is { } seconds && now >= tokens.ObtainedAt.AddSeconds(seconds);

    // The SDK's expiry check, moved earlier by a quarter of the lifetime (at most a minute).
    private static McpOAuthTokens Served(McpOAuthTokens tokens) => tokens.ExpiresIn is { } seconds
        ? tokens with { ExpiresIn = seconds - Math.Min(60, seconds / 4) }
        : tokens;

    public async ValueTask<McpOAuthTokens?> GetAsync(CancellationToken token)
    {
        if (pendingSignIn is not null)
        {
            // Only the client registration: no usable access or refresh token.
            var stored = (await store.ReadOAuthAsync(server, owner, token))?.Credential.Tokens;
            return stored is null ? null : stored with
            {
                AccessToken = "",
                RefreshToken = null,
                ExpiresIn = 0,
                Scope = null,
                ObtainedAt = DateTimeOffset.UnixEpoch
            };
        }
        if (current?.Credential.Tokens is { } cached && !Expired(Served(cached), DateTimeOffset.UtcNow)) return Served(cached);
        await sync.WaitAsync(token);
        try
        {
            current = await ReadCurrentAsync(token);
            if (current?.Credential.Tokens is not { } tokens) return null;
            if (!Expired(Served(tokens), DateTimeOffset.UtcNow) || HoldsLease()) return Served(tokens);
            var acquired = await gates.AcquireAsync(server, owner, generation, token);
            // Another connection may have refreshed while this one waited.
            current = await ReadCurrentAsync(token);
            if (current?.Credential.Tokens is not { } latest)
            {
                acquired.Dispose();
                return null;
            }
            if (!Expired(Served(latest), DateTimeOffset.UtcNow))
            {
                acquired.Dispose();
                return Served(latest);
            }
            (lease, leaseVersion) = (acquired, current.Version);
            return Served(latest);
        }
        finally { sync.Release(); }
    }

    // Tokens of another generation are not this connection's to use.
    private async Task<McpStore.OAuthSnapshot?> ReadCurrentAsync(CancellationToken token) =>
        await store.ReadOAuthAsync(server, owner, token) is { } snapshot && snapshot.Generation == generation ? snapshot : null;

    // The SDK's cancellation does not stop storing: the authorization server may already have rotated
    // the refresh token, so the new tokens are persisted within a bound of their own.
    private static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(10);

    public async ValueTask StoreAsync(McpOAuthTokens tokens, CancellationToken token)
    {
        using var bounded = new CancellationTokenSource(StoreTimeout);
        await sync.WaitAsync(bounded.Token);
        try
        {
            // A browser sign-in starts the next generation; a refresh replaces only the version it refreshed.
            if (pendingSignIn is { } signIn)
            {
                generation = await store.InstallSignInAsync(server, owner, signIn.Revision, generation, signIn.Initiator, tokens, bounded.Token)
                    ?? throw new McpException("sign_in_stale",
                        "The MCP server or the account that started this sign-in changed, so its tokens were not stored. Start the sign-in again.");
                pendingSignIn = null;
            }
            else await store.ReplaceOAuthTokensAsync(server, owner, generation, leaseVersion ?? current?.Version, tokens, bounded.Token);
            current = await ReadCurrentAsync(bounded.Token);
            ReleaseLease();
        }
        finally { sync.Release(); }
    }

    /// <summary>
    /// The SDK needs a browser sign-in. When this connection held the refresh lease, the expired
    /// tokens it served could not be refreshed: they are deleted if still stored.
    /// </summary>
    internal async Task AuthorizationNeededAsync(CancellationToken token)
    {
        await sync.WaitAsync(token);
        try
        {
            if (HoldsLease() && leaseVersion is not null)
                await store.ReplaceOAuthTokensAsync(server, owner, generation, leaseVersion, null, token);
            ReleaseLease();
        }
        finally { sync.Release(); }
    }

    // Whether this cache still holds the refresh lease; one released by its lifetime is forgotten, so
    // expired tokens are again handed out only under a newly acquired lease. Called under sync.
    private bool HoldsLease()
    {
        if (lease is { Released: true }) (lease, leaseVersion) = (null, null);
        return lease is not null;
    }

    private void ReleaseLease()
    {
        lease?.Dispose();
        (lease, leaseVersion) = (null, null);
    }

    public void Dispose() => ReleaseLease();
}

/// <summary>
/// OAuth 2.1 sign-in for <c>oauth</c> servers (docs/mcp.md#oauth). <see cref="StartAsync"/> opens a
/// sign-in connection through the SDK, which discovers the authorization server, registers or
/// selects the client and builds the authorization URL; Harness records a durable flow (the state's
/// SHA-256 and an expiry of at most ten minutes) and returns the URL for the browser. The callback route or the pasted address completes it once: Harness consumes the flow
/// by state, then the SDK checks state and the RFC 9207 <c>iss</c> and redeems the code with PKCE
/// and the resource indicator. The resulting connection becomes the discovery session and its tokens the
/// next credential generation. A flow belongs to the Administrator's session that started it and to the
/// configuration and generation it started under (spec 9.3): an unrelated browser neither completes nor
/// consumes it, and a stale one stores nothing.
/// On a per-account server (docs/mcp.md#per-account-credentials) any account signs in for itself: the flow is bound to
/// that account's session and to the generation of that account's own credential, the connection becomes that
/// account's own session, and nothing is published or stored for anyone else.
/// </summary>
internal sealed class McpOAuthService(McpStore store, McpConnectionManager connections, McpOAuthSettings settings)
{
    private readonly ConcurrentDictionary<Guid, Flow> flows = new();

    internal sealed record StartResult(Guid? FlowId, Uri? AuthorizationUrl, DateTimeOffset? ExpiresAt);

    internal sealed record PendingFlow(Guid FlowId, DateTimeOffset ExpiresAt);

    /// <summary>The Administrator's session starting or completing a sign-in.</summary>
    internal readonly record struct Initiator(Guid UserId, Guid SessionId);

    /// <summary>The sign-in waiting for the browser, if any: the server's shared one, or with <paramref name="owner"/> that account's own.</summary>
    internal PendingFlow? Pending(Guid serverId, Guid? owner = null) => flows.Values
        .Where(flow => flow.ServerId == serverId && flow.Owner == owner && flow.AuthorizationUrl is not null && !flow.Settled)
        .Select(flow => new PendingFlow(flow.Id, flow.ExpiresAt)).FirstOrDefault();

    internal async Task<StartResult> StartAsync(McpServerConfig server, Initiator initiator, CancellationToken token)
    {
        if (server.AuthKind != McpAuthKinds.OAuth)
            throw new McpException("not_oauth", $"MCP server '{server.Name}' does not use OAuth sign-in.");
        // Refused before discovery, registration and the browser step: the tokens could not be stored.
        if (store.CredentialStorageUnavailable() is { } storage) throw new McpException("credential_storage_unavailable", storage);
        var (redirect, unavailable) = await settings.RedirectAsync(token);
        if (redirect is null) throw new McpException("oauth_unavailable", unavailable!);
        // A per-account server's sign-in is the account's own: it replaces only that account's earlier attempt.
        Guid? owner = server.PerAccount ? initiator.UserId : null;
        foreach (var previous in flows.Values.Where(flow => flow.ServerId == server.Id && flow.Owner == owner))
            previous.Cancel();
        var flow = new Flow(this, server, initiator, owner,
            owner is { } account ? await store.AccountGenerationAsync(server.Id, account, token) : server.CredentialGeneration);
        flows[flow.Id] = flow;
        flow.Completion = Task.Run(async () =>
        {
            try { await connections.SignInAsync(server, initiator.UserId, flow.Authorize, redirect, flow.Cancellation.Token, flow.Generation); }
            finally
            {
                flow.Settle();
                flows.TryRemove(flow.Id, out _);
                flow.Cancellation.Dispose();
            }
        }, CancellationToken.None);
        // Its outcome is the server's status; a sign-in nobody completes ends without an observer.
        _ = flow.Completion.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        // The SDK reaches the browser step after discovery and registration, all within the connect timeout.
        var deadline = Task.Delay(TimeSpan.FromSeconds(server.ConnectTimeoutSeconds + 5), token);
        var ready = await Task.WhenAny(flow.UrlReady.Task, flow.Completion, deadline);
        if (flow.UrlReady.Task.IsCompletedSuccessfully) return new(flow.Id, flow.UrlReady.Task.Result, flow.ExpiresAt);
        // A connection that ended before the browser step settles the flow, which cancels UrlReady just before
        // Completion finishes: either one arriving first means the same, and Completion holds the outcome.
        if (ready != deadline)
        {
            try { await flow.Completion; } // Rethrows the connection failure.
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new McpException("sign_in_stale", $"The sign-in to MCP server '{server.Name}' was cancelled.");
            }
            return new(null, null, null);
        }
        flow.Cancel();
        token.ThrowIfCancellationRequested();
        throw new McpException("connect_failed", $"MCP server '{server.Name}' did not reach the sign-in step within {server.ConnectTimeoutSeconds + 5} s.");
    }

    /// <summary>Cancels every sign-in to the server, the shared one and each account's own (server change or deletion).</summary>
    internal void Cancel(Guid serverId)
    {
        foreach (var flow in flows.Values.Where(flow => flow.ServerId == serverId)) flow.Cancel();
    }

    /// <summary>Cancels one sign-in to the server: the shared one (sign-out), or with <paramref name="owner"/> that account's own.</summary>
    internal void Cancel(Guid serverId, Guid? owner)
    {
        foreach (var flow in flows.Values.Where(flow => flow.ServerId == serverId && flow.Owner == owner)) flow.Cancel();
    }

    /// <summary>
    /// Ends the sign-in waiting for the browser (the shared one, or with <paramref name="owner"/> that account's own) and
    /// waits until it has ended, so the next view shows none. The stored credential and the session opened with it are
    /// not touched: a cancelled sign-in connection ends without changing either (McpConnectionManager.SignInAsync). False
    /// when no sign-in was waiting.
    /// </summary>
    internal async Task<bool> CancelPendingAsync(Guid serverId, Guid? owner, CancellationToken token)
    {
        var waiting = flows.Values.Where(flow => flow.ServerId == serverId && flow.Owner == owner && !flow.Settled).ToArray();
        foreach (var flow in waiting) flow.Cancel();
        foreach (var flow in waiting)
        {
            // Its outcome (cancelled, as a rule) belongs to the sign-in's own observer.
            try { await flow.Completion.WaitAsync(TimeSpan.FromSeconds(10), token); }
            catch (Exception failure) when (failure is not OperationCanceledException || !token.IsCancellationRequested) { }
        }
        return waiting.Length > 0;
    }

    /// <summary>
    /// Whether this session started a sign-in with the state (used or not): what lets a User's browser finish its own,
    /// and be told plainly when its link was already used.
    /// </summary>
    internal async Task<bool> OwnsFlowAsync(Initiator initiator, string? state, CancellationToken token)
    {
        if (string.IsNullOrEmpty(state) || state.Length > 2048) return false;
        await using var connection = await SystemDb.OpenAsync(store.ConnectionString, token);
        await using var command = new NpgsqlCommand("""
            SELECT 1 FROM mcp_oauth_flows
            WHERE state_sha256=@state AND initiated_by_user_id=@user AND initiating_session_id=@session
            """, connection);
        command.Parameters.AddWithValue("state", Sha256(state));
        command.Parameters.AddWithValue("user", initiator.UserId);
        command.Parameters.AddWithValue("session", initiator.SessionId);
        return await command.ExecuteScalarAsync(token) is not null;
    }

    /// <summary>
    /// Completes a sign-in with the authorization response (the callback's or a pasted address's
    /// query). The flow is consumed by its state (and, on a server's paste route, that server) first, so
    /// a response is used at most once and one pasted into the wrong server's route stays usable on its
    /// own; then the SDK validates state and iss and exchanges the code. Returns the signed-in server's id.
    /// </summary>
    internal async Task<Guid> CompleteAsync(Initiator initiator, Guid? serverId, string? state, string? code, string? issuer, string? error,
        string? errorDescription, CancellationToken token)
    {
        if (string.IsNullOrEmpty(state) || state.Length > 2048)
            throw McpException.InvalidField("state", "The authorization response has no state; paste the complete address from the browser.");
        var consumed = await ConsumeAsync(initiator, serverId, state, token)
            ?? throw new McpException("sign_in_stale", serverId is null
                ? "This sign-in is unknown, was already used, or was started in another browser or Harness session. If it was started elsewhere, "
                    + "paste this page’s address there (Sign-in → “Paste the address instead”); otherwise start the sign-in again."
                : "This sign-in is unknown, was already used, or belongs to another MCP server (paste it where it was started).");
        if (!consumed.Current)
            throw new McpException("sign_in_stale", "This sign-in expired (sign-ins last ten minutes). Start it again.");
        // A callback for a server that was changed or replaced since cannot overwrite its credential.
        // (On a per-account server the generation is the one of the account's own credential.)
        if (await store.GetConfigAsync(consumed.ServerId, token) is not { } config || config.Revision != consumed.Revision
            || (config.PerAccount ? await store.AccountGenerationAsync(config.Id, initiator.UserId, token) : config.CredentialGeneration)
                != consumed.Generation)
            throw new McpException("sign_in_stale", "The MCP server changed after this sign-in started. Start it again.");
        if (!flows.TryGetValue(consumed.Id, out var flow) || flow.Settled)
            throw new McpException("sign_in_stale", "This sign-in is no longer active (it was cancelled, replaced or Harness restarted). Start it again.");
        if (!string.IsNullOrEmpty(error))
        {
            var detail = errorDescription is { Length: > 0 } description ? $": {TextBounds.BoundDiagnostic(description, 300)}" : ".";
            flow.Fail(new McpException("sign_in_denied",
                $"The authorization server refused the sign-in ({TextBounds.BoundDiagnostic(error, 80)}){detail}"));
        }
        else if (string.IsNullOrEmpty(code) || code.Length > 4096)
            flow.Fail(McpException.InvalidField("code", "The authorization response has no code."));
        else flow.Respond(new(code, state, string.IsNullOrEmpty(issuer) ? null : issuer));
        try { await flow.Completion.WaitAsync(TimeSpan.FromSeconds(flow.ConnectTimeoutSeconds + 60), token); }
        catch (TimeoutException)
        {
            throw new McpException("connect_failed", "The sign-in was accepted, but connecting to the MCP server did not finish in time.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new McpException("sign_in_stale", "The sign-in was cancelled (signed out, replaced or the server changed). Start it again.");
        }
        return consumed.ServerId;
    }

    /// <summary>Parses a pasted callback address: its query must carry the authorization response.</summary>
    internal static (string? Code, string? State, string? Issuer, string? Error, string? ErrorDescription) ParseCallbackUrl(string url)
    {
        if (url.Length > 8192 || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed) || parsed.Query.Length < 2)
            throw McpException.InvalidField("callbackUrl", "Paste the complete address from the browser's address bar after signing in (it contains code= and state=).");
        var query = HttpUtility.ParseQueryString(parsed.Query);
        return (query["code"], query["state"], query["iss"], query["error"], query["error_description"]);
    }

    private sealed record Consumed(Guid Id, Guid ServerId, bool Current, long Revision, long Generation);

    // Only its initiating session can use a flow up; for anyone else it does not exist.
    private async Task<Consumed?> ConsumeAsync(Initiator initiator, Guid? serverId, string state, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(store.ConnectionString, token);
        await using var command = new NpgsqlCommand("""
            UPDATE mcp_oauth_flows SET consumed_at=clock_timestamp()
            WHERE state_sha256=@state AND initiated_by_user_id=@user AND initiating_session_id=@session AND consumed_at IS NULL
              AND (@server::uuid IS NULL OR server_id=@server)
            RETURNING id, server_id, expires_at > clock_timestamp(), configuration_revision, credential_generation
            """, connection);
        command.Parameters.AddWithValue("state", Sha256(state));
        command.Parameters.Add(new NpgsqlParameter("server", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = serverId ?? (object)DBNull.Value });
        command.Parameters.AddWithValue("user", initiator.UserId);
        command.Parameters.AddWithValue("session", initiator.SessionId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? new(reader.GetGuid(0), reader.GetGuid(1), reader.GetBoolean(2), reader.GetInt64(3), reader.GetInt64(4)) : null;
    }

    private async Task RecordAsync(Flow flow, string state, CancellationToken token)
    {
        await using var connection = await SystemDb.OpenAsync(store.ConnectionString, token);
        // Each server keeps only its unexpired flows.
        await using var command = new NpgsqlCommand("""
            DELETE FROM mcp_oauth_flows WHERE server_id=@server AND (expires_at < clock_timestamp() OR consumed_at IS NOT NULL);
            INSERT INTO mcp_oauth_flows(id, initiated_by_user_id, initiating_session_id, server_id, configuration_revision,
                credential_generation, state_sha256, created_at, expires_at)
            SELECT @id, @user, @session, @server, @revision, @generation, @state, now.at, now.at + @lifetime
            FROM (SELECT clock_timestamp() AS at) now
            RETURNING expires_at
            """, connection);
        command.Parameters.AddWithValue("id", flow.Id);
        command.Parameters.AddWithValue("user", flow.Initiator.UserId);
        command.Parameters.AddWithValue("session", flow.Initiator.SessionId);
        command.Parameters.AddWithValue("server", flow.ServerId);
        command.Parameters.AddWithValue("revision", flow.Revision);
        command.Parameters.AddWithValue("generation", flow.Generation);
        command.Parameters.AddWithValue("state", Sha256(state));
        command.Parameters.AddWithValue("lifetime", McpOAuthSettings.FlowLifetime);
        flow.ExpiresAt = new DateTimeOffset((DateTime)(await command.ExecuteScalarAsync(token))!, TimeSpan.Zero);
    }

    private static string Sha256(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>One sign-in attempt: the SDK's browser step, waiting for the response.</summary>
    /// <param name="owner">The account signing in for itself on a per-account server; null for the shared sign-in.</param>
    /// <param name="generation">The generation of the credential the sign-in replaces: the server's, or that account's own.</param>
    private sealed class Flow(McpOAuthService service, McpServerConfig server, Initiator initiator, Guid? owner, long generation)
    {
        private readonly TaskCompletionSource<McpAuthorizationResponse> response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int settled;
        internal Guid Id { get; } = Guid.NewGuid();
        internal Initiator Initiator => initiator;
        internal Guid ServerId => server.Id;
        internal long Revision => server.Revision;
        internal Guid? Owner => owner;
        internal long Generation => generation;
        internal int ConnectTimeoutSeconds => server.ConnectTimeoutSeconds;
        internal CancellationTokenSource Cancellation { get; } = new(McpOAuthSettings.FlowLifetime + TimeSpan.FromMinutes(1));
        internal TaskCompletionSource<Uri> UrlReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Uri? AuthorizationUrl => UrlReady.Task.IsCompletedSuccessfully ? UrlReady.Task.Result : null;
        internal DateTimeOffset ExpiresAt { get; set; } = DateTimeOffset.UtcNow + McpOAuthSettings.FlowLifetime;
        internal Task Completion { get; set; } = Task.CompletedTask;
        internal bool Settled => Volatile.Read(ref settled) != 0;

        internal async Task<McpAuthorizationResponse> Authorize(McpAuthorizationRequest request, CancellationToken token)
        {
            var url = request.AuthorizationUrl;
            if (!McpOAuthSettings.IsBrowserUrl(url))
                throw new McpException("sign_in_failed",
                    $"MCP server '{server.Name}': the authorization server's sign-in address must use https (or http to this machine); refusing {TextBounds.BoundDiagnostic(url.Scheme, 20)}:.");
            if (UrlReady.Task.IsCompleted)
                throw new McpException("sign_in_failed", $"MCP server '{server.Name}' asked for a second sign-in in one attempt; start the sign-in again.");
            var query = HttpUtility.ParseQueryString(url.Query);
            var state = query["state"] ?? throw new McpException("sign_in_failed", "The authorization request carries no state.");
            await service.RecordAsync(this, state, token);
            UrlReady.TrySetResult(url);
            var remaining = ExpiresAt - DateTimeOffset.UtcNow;
            try { return await response.Task.WaitAsync(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, token); }
            catch (TimeoutException)
            {
                throw new McpException("sign_in_expired", $"The sign-in to MCP server '{server.Name}' expired after ten minutes; start it again.");
            }
        }

        internal void Respond(McpAuthorizationResponse value) => response.TrySetResult(value);
        internal void Fail(Exception failure) => response.TrySetException(failure);

        internal void Cancel()
        {
            response.TrySetCanceled();
            try { Cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        internal void Settle()
        {
            Interlocked.Exchange(ref settled, 1);
            UrlReady.TrySetCanceled();
            response.TrySetCanceled();
        }
    }
}
