using System.Collections.Concurrent;
using System.Text.Json;

/// <summary>
/// Holds the Harness server process's MCP connections (docs/mcp.md#execution), partitioned by consuming
/// owner, server and configuration generation (spec 9.3). Each owner has at most one session per server,
/// private to it: responses, progress, elicitations, resource listings and failures stay there, and
/// nothing an owner's session sees reaches the registry or another owner. The credential is shared.
/// A separate discovery session, under no owner, is the only source of registry facts: an Administrator's
/// Test, Refresh or sign-in publish its listing, and it opens by itself when a consuming session first
/// connects so a change upstream reaches review. What it finds by itself is quarantined.
/// Sessions start lazily and are replaced when the server's revision or credential generation changes.
/// A failed connect is retried after an exponential backoff (1, 2, 4, 8 s); five failures within ten minutes
/// mark that session failed until it is reconnected (a configuration refusal before the server is
/// contacted is not a failure). Calls never retry: a call whose connection breaks has an uncertain outcome.
/// An <c>oauth</c> server connects only with stored tokens (its connections refresh them through
/// <see cref="McpOAuthTokenCache"/>, one refresh per credential generation); when it needs a browser
/// sign-in the session stops and reports <c>sign_in_required</c> until an Administrator's
/// <see cref="SignInAsync"/> installs a new generation (docs/mcp.md#oauth).
/// A per-account server (docs/mcp.md#per-account-credentials) has no shared credential and so no discovery session: an
/// owner's session carries only that owner's own credential, an owner without one is told to sign in and the server is
/// not contacted, and an Administrator's Test or Refresh lists it once over a connection made with that Administrator's
/// own credential and closed afterwards. No path here reads another account's credential or a shared one for it.
/// </summary>
internal sealed class McpConnectionManager(McpStore store, IMcpClientFactory factory, TimeProvider clock,
    ILogger<McpConnectionManager> logger, McpOAuthSettings oauthSettings, McpOAuthRefreshGates refreshGates) : IAsyncDisposable
{
    internal const int FailureLimit = 5;
    internal static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    internal const int MaxConcurrentCalls = 8;
    private static readonly TimeSpan ListChangeDebounce = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);
    // Consumer null is the discovery session.
    private readonly ConcurrentDictionary<(Guid? Consumer, Guid Server), Entry> entries = new();
    // Sessions (with their server) that an Administrator's switch retired and that still have calls in flight.
    private readonly ConcurrentDictionary<Entry, Guid> finishing = new();
    private int disposed;

    private sealed class Entry(Guid? consumer)
    {
        internal readonly Guid? Consumer = consumer;
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly SemaphoreSlim Calls = new(MaxConcurrentCalls, MaxConcurrentCalls);
        internal readonly List<DateTimeOffset> Failures = [];
        internal IMcpSession? Session;
        // Cancelled when the session closes, so what is in flight settles instead of waiting on a server that is
        // being left. Replaced, never disposed: a call may be reading it as it closes.
        internal CancellationTokenSource Lifetime = new();
        internal long Revision;
        internal long CredentialGeneration;
        // On a per-account server: the generation of the owner's own credential this entry's session and state belong to
        // (0: none). A removed or replaced credential has another generation, so its session is never used again.
        internal long AccountGeneration;
        internal string State = McpStatus.Unknown;
        internal string? Error;
        internal DateTimeOffset? RetryAt;
        internal int RefreshQueued;
        internal int DiscoveryQueued;
        internal int OwnListingQueued;
        internal McpStaticCredential? Credential;
        // Values redacted from this connection's diagnostics (static credential or OAuth secrets, and
        // for a consuming owner the server's address, which only Administrators see).
        internal IReadOnlyList<string> Secrets = [];
        internal McpOAuthTokenCache? Tokens;
        // The scope an established OAuth connection was refused for (step-up); a sign-in adds it.
        internal string? StepUpScope;
        // No longer in the table: a caller that was waiting for it, or for a turn on it, starts over.
        internal volatile bool Abandoned;

        internal bool IsFor(McpServerConfig server) => Revision == server.Revision && CredentialGeneration == server.CredentialGeneration;
        internal bool IsNewerThan(McpServerConfig server) => server.Revision < Revision || server.CredentialGeneration < CredentialGeneration;
    }

    private Entry? Live(Guid? consumer, McpServerConfig server) =>
        entries.TryGetValue((consumer, server.Id), out var entry) && entry.IsFor(server) ? entry : null;

    /// <summary>
    /// The Administrator's view: the discovery session when this process has one, otherwise the last persisted state.
    /// A step-up the viewing Administrator's own session was refused for shows too; no other owner's outcome does.
    /// A server that is off reads <c>disabled</c>; an Administrator may still test it, so its error is the failure of
    /// the last discovery attempt, or null when that connected or none was made.
    /// </summary>
    internal (string Status, string? Error) Status(McpServerRow row, Guid? viewer = null)
    {
        var server = row.Config;
        var live = Live(null, server);
        if (!server.Enabled)
        {
            var (state, failure) = live is not null && live.State != McpStatus.Unknown ? (live.State, live.Error) : (row.LastStatus, row.LastError);
            return (McpStatus.Disabled, state is McpStatus.Error or McpStatus.Failed or McpStatus.NeedsAuth ? failure : null);
        }
        if (server.AuthKind == McpAuthKinds.OAuth && !server.PerAccount)
        {
            if (!row.Credential.HasToken)
                return (McpStatus.NeedsAuth, live is { State: McpStatus.NeedsAuth, Error: { } reason } ? reason : SignInPrompt(server));
            if ((live?.StepUpScope ?? (viewer is { } own ? Live(own, server)?.StepUpScope : null)) is { } scope)
                return (McpStatus.NeedsAuth, StepUpPrompt(server, scope));
        }
        return live is not null && live.State != McpStatus.Unknown ? (live.State, live.Error) : (row.LastStatus, row.LastError);
    }

    /// <summary>
    /// What one consuming owner sees: its own session when it has one. Otherwise the shared state in words,
    /// without the administrative status text (it can name the server's address), and never another owner's.
    /// </summary>
    /// <param name="hasOwnCredential">On a per-account server: whether this owner has entered its own credential or signed in.</param>
    internal (string Status, string? Error) ConsumerStatus(McpServerRow row, Guid owner, bool hasOwnCredential = false)
    {
        var server = row.Config;
        if (!server.Enabled) return (McpStatus.Disabled, Unavailable(row));
        var live = Live(owner, server);
        if (server.PerAccount)
        {
            // Only this owner's own facts: the instance's last status comes from some Administrator's credential.
            if (!hasOwnCredential) return (McpStatus.NeedsAuth, SignInPrompt(server));
            if (live?.StepUpScope is { } needed) return (McpStatus.NeedsAuth, StepUpPrompt(server, needed));
            return live is not null && live.State != McpStatus.Unknown ? (live.State, live.Error) : (McpStatus.Unknown, null);
        }
        if (server.AuthKind == McpAuthKinds.OAuth)
        {
            if (!row.Credential.HasToken) return (McpStatus.NeedsAuth, SignInPrompt(server));
            if (live?.StepUpScope is { } scope) return (McpStatus.NeedsAuth, StepUpPrompt(server, scope));
        }
        if (live is not null && live.State != McpStatus.Unknown) return (live.State, live.Error);
        return row.LastStatus == McpStatus.NeedsAuth ? (McpStatus.NeedsAuth, SignInPrompt(server)) : (row.LastStatus, null);
    }

    private static string Unavailable(McpServerRow row) => row.Retired
        ? $"An Administrator removed MCP server '{row.Config.Name}'."
        : $"An Administrator switched MCP server '{row.Config.Name}' off for every account.";

    internal static string SignInPrompt(McpServerConfig server) => server.PerAccount
        ? $"MCP server '{server.Name}' needs your own {(server.AuthKind == McpAuthKinds.OAuth ? "sign-in" : "credential")} (Account → MCP servers)."
        : $"MCP server '{server.Name}' needs an Administrator to sign in (Settings → MCP servers).";

    private static string StepUpPrompt(McpServerConfig server, string scope) =>
        $"MCP server '{server.Name}' needs additional permission ({TextBounds.BoundDiagnostic(scope, 300)}). "
        + (server.PerAccount ? "Sign in again in Account → MCP servers to grant it." : "An Administrator can sign in again in Settings → MCP servers to grant it.");

    /// <summary>The scope a step-up sign-in must add: what discovery or this viewer's own session was refused for.</summary>
    internal string? StepUpScope(McpServerConfig server, Guid viewer) =>
        (server.PerAccount ? null : Live(null, server)?.StepUpScope) ?? Live(viewer, server)?.StepUpScope;

    /// <summary>An open session for this configuration (with its entry), connecting when needed.</summary>
    /// <param name="consumer">The consuming owner, or null for the discovery session.</param>
    /// <param name="approve">Discovery only: an Administrator asked, so what a new session lists is published.</param>
    private async Task<(IMcpSession Session, Entry Entry)> AcquireAsync(McpServerConfig server, Guid? consumer, CancellationToken token,
        bool force = false, bool approve = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        // An Administrator may test a server before enabling it; no owner can use one that is off.
        if (consumer is not null && !server.Enabled)
            throw new McpException("server_disabled", $"An Administrator switched MCP server '{server.Name}' off.");
        // A per-account server has no credential that belongs to nobody, so it has no discovery session.
        if (consumer is null && server.PerAccount)
            throw new McpException("needs_auth", $"MCP server '{server.Name}' uses per-account credentials: it has no shared connection.");
        var entry = entries.GetOrAdd((consumer, server.Id), key => new Entry(key.Consumer));
        await entry.Gate.WaitAsync(token);
        if (entry.Abandoned)
        {
            entry.Gate.Release();
            return await AcquireAsync(server, consumer, token, force, approve);
        }
        try
        {
            // The owner's credential as it is stored now. The routes that change it close this session afterwards, but
            // a request that ends between the two must not leave a removed or replaced credential in use: every use
            // checks the generation, which costs one indexed read beside a network call.
            var ownGeneration = server.PerAccount && consumer is { } holder ? await store.AccountGenerationAsync(server.Id, holder, token) : 0;
            if (entry.Session is { } open && entry.IsFor(server) && entry.AccountGeneration == ownGeneration && !open.Completion.IsCompleted && !force)
                return (open, entry);
            // A caller that read the configuration before a change must not replace the newer connection.
            if (entry.IsNewerThan(server)) throw RevisionConflict(server);
            await CloseAsync(entry);
            // Settlement closes an account's sessions from a snapshot of its entries, taken after the denial committed. An entry
            // in that snapshot is closed behind this gate; one added later reads the denial here, so none opens behind it.
            if (consumer is { } owner && !await AccountDirectory.IsActiveAsync(store.ConnectionString, owner, token))
                throw new McpException("account_inactive", "This account can no longer use MCP servers.");
            // Another credential starts over: the old one's refusal, backoff and failures say nothing about it.
            if (!entry.IsFor(server) || entry.AccountGeneration != ownGeneration) Reset(entry, server);
            entry.AccountGeneration = ownGeneration;
            var now = clock.GetUtcNow();
            // Until an Administrator signs in, an OAuth server is not contacted.
            if (entry.State == McpStatus.NeedsAuth && !force)
                throw new McpException("needs_auth", entry.Error ?? SignInPrompt(server));
            if (!force)
            {
                if (entry.State == McpStatus.Failed)
                    throw new McpException("server_failed",
                        $"MCP server '{server.Name}' failed {FailureLimit} times within ten minutes and is paused. " +
                        $"Reconnect it with /mcp reconnect {server.Name}. Last error: {entry.Error}");
                if (entry.RetryAt is { } retry && retry > now)
                    throw new McpException("connect_failed",
                        $"MCP server '{server.Name}' is unavailable; the next connection attempt is in {Math.Ceiling((retry - now).TotalSeconds):0} s. Last error: {entry.Error}");
            }
            else Reset(entry, server);
            entry.State = McpStatus.Connecting;
            var contacted = false;
            // Whether a credential was there to present: a refusal then means it was not accepted, not that none was entered.
            var presented = false;
            try
            {
                // The one place a consuming session's credential is chosen: on a per-account server only the consumer's own.
                var account = server.PerAccount ? consumer : null;
                entry.Credential = server.AuthKind is not (McpAuthKinds.Headers or McpAuthKinds.Bearer) ? null
                    : account is { } self ? await store.ReadAccountCredentialAsync(server.Id, self, token)
                    : await store.ReadCredentialAsync(server.Id, token);
                entry.Secrets = SecretsOf(entry, server, entry.Credential?.Secrets());
                presented = entry.Credential is not null;
                if (server.AuthKind is McpAuthKinds.Headers or McpAuthKinds.Bearer && entry.Credential is null)
                    throw account is not null ? new McpSignInRequiredException(null, stepUp: false)
                        : new McpException("invalid_credential",
                            $"MCP server '{server.Name}' uses {server.AuthKind} authentication but has no saved credential. An Administrator can add it in Settings → MCP servers.");
                McpOAuthOptions? oauth = null;
                if (server.AuthKind == McpAuthKinds.OAuth)
                {
                    var stored = (await store.ReadOAuthAsync(server.Id, account, token))?.Credential;
                    if (stored?.Tokens is null) throw new McpSignInRequiredException(null, stepUp: false);
                    presented = true;
                    entry.Secrets = SecretsOf(entry, server, stored.Secrets());
                    oauth = await OAuthOptionsAsync(server, entry, stored.Client, account, token);
                }
                // The credential belongs to this revision only if the server did not change meanwhile
                // (a change replaces both in one transaction): never send one revision's credential to another's URL.
                if (await store.GetConfigAsync(server.Id, token) is not { } current || current.Revision != server.Revision
                    || current.CredentialGeneration != server.CredentialGeneration)
                    throw RevisionConflict(server);
                contacted = true;
                var session = await ConnectAsync(server, entry, oauth, null, token, probe: force);
                try { await InstallAsync(server, entry, session, approve, token); }
                catch when (!ReferenceEquals(entry.Session, session))
                {
                    await DisposeQuietlyAsync(session);
                    throw;
                }
                return (session, entry);
            }
            catch (Exception failure) when (McpFailure.SignInRequired(failure) is not null
                && (failure is not OperationCanceledException || !token.IsCancellationRequested))
            {
                // Not a connection failure: no backoff, no attempts until an Administrator signs in.
                await CloseAsync(entry);
                entry.State = McpStatus.NeedsAuth;
                entry.Error = McpFailure.SignInRequired(failure)!.StepUp || presented
                    ? SignInNotAccepted(server) : SignInPrompt(server);
                await RecordAsync(server, entry);
                throw new McpException("needs_auth", entry.Error);
            }
            catch (McpException refusal) when (!contacted && refusal.Code != "revision_conflict")
            {
                // A configuration refusal before the server was contacted (no saved credential, an
                // unusable credential key, no OAuth callback): not a connection failure, so it neither
                // counts toward the pause nor backs off; the next use checks the configuration again.
                await CloseAsync(entry);
                entry.State = McpStatus.Error;
                entry.Error = Describe(server, refusal, Redactions(entry));
                await RecordAsync(server, entry);
                throw;
            }
            catch (Exception failure) when (failure is not McpException { Code: "revision_conflict" }
                && (failure is not OperationCanceledException || !token.IsCancellationRequested))
            {
                var message = Describe(server, failure, Redactions(entry));
                await CloseAsync(entry);
                // The pause starts now, not when the attempt did: a connect timeout can outlast the whole backoff.
                now = clock.GetUtcNow();
                entry.Failures.RemoveAll(time => now - time > FailureWindow);
                entry.Failures.Add(now);
                entry.Error = message;
                entry.State = entry.Failures.Count >= FailureLimit ? McpStatus.Failed : McpStatus.Error;
                entry.RetryAt = now + TimeSpan.FromSeconds(Math.Pow(2, entry.Failures.Count - 1));
                await RecordAsync(server, entry);
                throw failure as McpException ?? new McpException("connect_failed", $"MCP server '{server.Name}': {message}");
            }
            catch
            {
                await CloseAsync(entry);
                entry.State = McpStatus.Unknown;
                throw;
            }
        }
        finally { entry.Gate.Release(); }
    }

    // A consuming owner's diagnostics never name the address it was not given.
    private static string[] SecretsOf(Entry entry, McpServerConfig server, IEnumerable<string>? credential) =>
        [.. credential ?? [], .. entry.Consumer is null ? [] : new[] { server.Url.AbsoluteUri, server.Url.Authority, server.Url.Host }];

    private static McpException RevisionConflict(McpServerConfig server) =>
        new("revision_conflict", $"MCP server '{server.Name}' changed while it was being used; nothing was sent. Retry with its current settings.");

    // Makes a new connection the session of its partition; the caller closes one this does not install. Only the
    // discovery session lists anything: a consuming owner's listing stays with that owner (spec 9.3). What discovery
    // lists unasked only reaches review: tools it has not seen are held back, and the rest of the registry stays.
    private async Task InstallAsync(McpServerConfig server, Entry entry, IMcpSession session, bool approve, CancellationToken token)
    {
        if (entry.Consumer is null)
            using (var listing = ListingDeadline(server, token))
            {
                var tools = await session.ListToolsAsync(listing.Token);
                await store.ReconcileToolsAsync(server.Id, server.Revision, tools, listing.Token, approve ? session.Features : null, approve);
                if (approve) await DiscoverAsync(server, session, listing.Token);
            }
        entry.Session = session;
        entry.State = McpStatus.Connected;
        entry.Error = null;
        entry.RetryAt = null;
        entry.Failures.Clear();
        if (entry.Consumer is null)
            await store.RecordConnectionAsync(server.Id, server.Revision, McpStatus.Connected, null,
                session.ProtocolVersion, session.ServerInfo, session.Instructions, discovery: approve, token, session.Features);
        else if (!server.PerAccount) QueueDiscovery(server);
        else await RecordOwnListingAsync(server, entry, session, token);
    }

    // A per-account server may advertise differently to each credential, and the registry holds what one Administrator's
    // saw. Each owner's own session therefore says what that owner is offered: its listing is recorded as hashes with the
    // owner's credential (McpAccountListing), and only what matches the registry's definition reaches the owner's views
    // and runs. Nothing here reaches the registry or another owner. A listing that fails leaves the last one: the
    // session still serves what the owner was offered, and the next connection lists again.
    private async Task RecordOwnListingAsync(McpServerConfig server, Entry entry, IMcpSession session, CancellationToken token)
    {
        if (entry.Consumer is not { } owner) return;
        try
        {
            using var listing = ListingDeadline(server, token);
            var tools = await session.ListToolsAsync(listing.Token);
            IReadOnlyList<McpAdvertisedPrompt> prompts = session.Features.Prompts
                ? (await ListAllAsync(cursor => session.ListPromptsAsync(cursor, listing.Token), McpStore.MaxPromptsPerServer)).Items : [];
            await store.RecordAccountListingAsync(server.Id, owner, entry.AccountGeneration,
                McpAccountListing.Of(server.Name, tools, prompts, session.Instructions), listing.Token);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException && (failure is not OperationCanceledException || !token.IsCancellationRequested))
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("MCP server {ServerId}: an account's own listing could not be read ({ErrorType}); its last listing is kept",
                    server.Id, failure.GetType().Name);
        }
    }

    /// <summary>
    /// Asks for a new listing on one owner's own session of a per-account server, in the background: after an
    /// Administrator published a newer registry listing than that owner's session has seen. It connects with the
    /// owner's own credential when no session is open (which lists), and otherwise lists on the open session.
    /// </summary>
    internal void QueueOwnListing(Guid serverId, Guid owner)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var entry = entries.GetOrAdd((owner, serverId), key => new Entry(key.Consumer));
        if (Interlocked.Exchange(ref entry.OwnListingQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                if (await store.GetConfigAsync(serverId, CancellationToken.None) is not { PerAccount: true, Enabled: true } server) return;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(server.ConnectTimeoutSeconds * 2));
                var before = entry.Session;
                var (session, live) = await AcquireAsync(server, owner, timeout.Token);
                // A session that was already open has not listed since it connected.
                if (ReferenceEquals(before, session)) await RecordOwnListingAsync(server, live, session, timeout.Token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("An account's own listing of MCP server {ServerId} failed ({ErrorType})", serverId, exception.GetType().Name);
            }
            finally
            {
                // Not again at once: the views that ask are read often, and a server that refuses would be asked each time.
                await Task.Delay(TimeSpan.FromSeconds(30), CancellationToken.None);
                Interlocked.Exchange(ref entry.OwnListingQueued, 0);
            }
        });
    }

    // A consuming session is what shows the server is in use: discovery opens beside it, once per configuration.
    private void QueueDiscovery(McpServerConfig server)
    {
        if (Volatile.Read(ref disposed) != 0) return;
        var entry = entries.GetOrAdd((null, server.Id), key => new Entry(key.Consumer));
        if (entry.IsFor(server) && (entry.Session is not null || entry.State != McpStatus.Unknown)) return;
        if (Interlocked.Exchange(ref entry.DiscoveryQueued, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(server.ConnectTimeoutSeconds * 2));
                await AcquireAsync(server, null, timeout.Token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Its outcome is the discovery session's own status; consuming sessions do not depend on it.
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("Automatic discovery of MCP server {ServerId} failed ({ErrorType})", server.Id, exception.GetType().Name);
            }
            finally { Interlocked.Exchange(ref entry.DiscoveryQueued, 0); }
        });
    }

    internal const int MaxListPages = 20;
    internal const int MaxCountedResources = 1_000;
    internal const int MaxCountedTemplates = 200;

    // Prompts and resource counts are listed with the tools an Administrator's Test, Refresh or sign-in publishes.
    // A server that fails to list them keeps its last recorded listing: its tools stay usable, and the next
    // listing tries again.
    private async Task DiscoverAsync(McpServerConfig server, IMcpSession session, CancellationToken token)
    {
        var features = session.Features;
        if (await TryListAsync(server, "prompts", async () => features.Prompts
                ? (await ListAllAsync(cursor => session.ListPromptsAsync(cursor, token), McpStore.MaxPromptsPerServer + 1)).Items
                : null, token) is var (listed, prompts) && listed)
            await store.ReconcilePromptsAsync(server.Id, server.Revision, prompts, token);
        // Without the capability the counts are cleared, so they never describe a capability the server lacks.
        if (await TryListAsync(server, "resources", async () =>
            {
                if (!features.Resources) return null;
                var resources = await ListAllAsync(cursor => session.ListResourcesAsync(cursor, token), MaxCountedResources);
                var templates = await ListAllAsync(cursor => session.ListResourceTemplatesAsync(cursor, token), MaxCountedTemplates);
                return new McpResourceCounts(resources.Items.Count, templates.Items.Count, resources.Complete && templates.Complete);
            }, token) is var (counted, counts) && counted)
            await store.RecordResourceCountsAsync(server.Id, server.Revision, counts, token);
    }

    private async Task<(bool Listed, T? Value)> TryListAsync<T>(McpServerConfig server, string what, Func<Task<T?>> list,
        CancellationToken token) where T : class
    {
        try { return (true, await list()); }
        catch (Exception failure) when (failure is not McpException && (failure is not OperationCanceledException || !token.IsCancellationRequested))
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("MCP server {ServerId} {What} could not be listed ({ErrorType}); the last listing is kept",
                    server.Id, what, failure.GetType().Name);
            return (false, null);
        }
    }

    // Follows cursors until the listing ends or reaches its bound (items or pages); Complete says which.
    internal static async Task<(IReadOnlyList<T> Items, bool Complete)> ListAllAsync<T>(Func<string?, Task<McpPage<T>>> page, int maximum)
    {
        var items = new List<T>();
        string? cursor = null;
        for (var pages = 0; pages < MaxListPages; pages++)
        {
            var next = await page(cursor);
            var room = maximum - items.Count;
            items.AddRange(next.Items.Take(room));
            if (next.Items.Count > room) return (items, false);
            if (next.NextCursor is null) return (items, true);
            if (items.Count >= maximum || next.NextCursor == cursor) return (items, false);
            cursor = next.NextCursor;
        }
        return (items, false);
    }

    // The era is cached per server: a legacy server is reconnected with its negotiated version
    // (no server/discover probe); if that fails the next attempt probes again, and a forced connection
    // (Test, Reconnect) always probes, so a server that changed its protocol is learned again.
    private async Task<IMcpSession> ConnectAsync(McpServerConfig server, Entry entry, McpOAuthOptions? oauth,
        TimeSpan? initializationTimeout, CancellationToken token, bool probe = false)
    {
        var pinned = !probe && server.ProtocolEra is { } era && era != "2026-07-28" && entry.Failures.Count == 0 ? era : null;
        var request = new McpConnectRequest(server, entry.Credential, pinned, ChangeHandler(server, entry.Consumer), oauth, initializationTimeout);
        return await factory.ConnectAsync(request, token);
    }

    // A stored-token connection: it refreshes through the cache and never opens a browser. When the
    // SDK needs one, the expired tokens it could not refresh are invalidated and the connect (or,
    // on an established connection, the call: a step-up) stops with McpSignInRequiredException.
    private async Task<McpOAuthOptions> OAuthOptionsAsync(McpServerConfig server, Entry entry, McpOAuthClient? client, Guid? account,
        CancellationToken token)
    {
        var (redirect, unavailable) = await oauthSettings.RedirectAsync(token);
        if (redirect is null) throw new McpException("needs_auth", $"MCP server '{server.Name}': {unavailable}");
        // An account's own tokens are cached for the generation of that account's credential, not the server's.
        var tokens = account is { } owner
            ? new McpOAuthTokenCache(store, refreshGates, server.Id, await store.AccountGenerationAsync(server.Id, owner, token), owner: owner)
            : new McpOAuthTokenCache(store, refreshGates, server.Id, server.CredentialGeneration);
        entry.Tokens?.Dispose();
        entry.Tokens = tokens;
        return new McpOAuthOptions(redirect, client, oauthSettings.ClientMetadataUrl, tokens, NoBrowser(entry, tokens), scopes => scopes);
    }

    // The browser step of a connection that must not open one: it reports the sign-in the server
    // needs after invalidating unrefreshable tokens. It is a step-up (with the scopes the SDK would
    // request) only on an established connection whose request was refused with 403
    // insufficient_scope; otherwise the saved sign-in itself was not accepted (expired, revoked).
    private static Func<McpAuthorizationRequest, CancellationToken, Task<McpAuthorizationResponse>> NoBrowser(Entry entry,
        McpOAuthTokenCache tokens) => async (request, cancellation) =>
    {
        var stepUp = ReferenceEquals(entry.Tokens, tokens) && entry.Session is not null && McpHttp.ChallengeObservation.InsufficientScopeObserved;
        await tokens.AuthorizationNeededAsync(cancellation);
        throw new McpSignInRequiredException(stepUp ? System.Web.HttpUtility.ParseQueryString(request.AuthorizationUrl.Query)["scope"] : null, stepUp);
    };

    /// <summary>
    /// Runs a browser sign-in on a new connection (the SDK's authorization code flow, through
    /// <paramref name="authorize"/>) and, once it is connected, makes it the discovery session. Storing its
    /// tokens advances the credential generation, so every owner's session of the old one closes here. Existing
    /// sessions keep serving calls meanwhile. Scopes a step-up asked for are added.
    /// </summary>
    /// <remarks>
    /// On a per-account server the sign-in is the initiator's own: its tokens are stored as that account's credential
    /// (<paramref name="generation"/> is the generation of the one it replaces), the connection becomes that account's
    /// own session, and no listing is published and no other session is touched.
    /// </remarks>
    /// <param name="initiator">The Administrator whose sign-in this is; the tokens are stored only while they still are one.
    /// On a per-account server: the account signing in for itself, of any role, while it is active.</param>
    internal async Task SignInAsync(McpServerConfig server, Guid initiator,
        Func<McpAuthorizationRequest, CancellationToken, Task<McpAuthorizationResponse>> authorize, Uri redirect, CancellationToken token,
        long? generation = null)
    {
        Guid? account = server.PerAccount ? initiator : null;
        var entry = entries.GetOrAdd((account, server.Id), key => new Entry(key.Consumer));
        var stored = (await store.ReadOAuthAsync(server.Id, account, token))?.Credential;
        var stepUp = StepUpScope(server, initiator);
        var tokens = new McpOAuthTokenCache(store, refreshGates, server.Id,
            account is null ? server.CredentialGeneration : generation ?? await store.AccountGenerationAsync(server.Id, initiator, token),
            new(server.Revision, initiator), account);
        // The browser step belongs to the sign-in; once installed, the connection never opens one.
        Func<McpAuthorizationRequest, CancellationToken, Task<McpAuthorizationResponse>>? installed = null;
        var oauth = new McpOAuthOptions(redirect, stored?.Client, oauthSettings.ClientMetadataUrl, tokens,
            (request, cancellation) => (Volatile.Read(ref installed) ?? authorize)(request, cancellation),
            scopes => stepUp is null ? scopes
                : (scopes ?? []).Union(stepUp.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal).ToArray());
        IMcpSession session;
        // An account's own sign-in is a consuming owner's: its failure text never names the address it was not given.
        var secrets = SecretsOf(entry, server, stored?.Secrets());
        try
        {
            var pinned = server.ProtocolEra is { } era && era != "2026-07-28" ? era : null;
            session = await factory.ConnectAsync(new(server, null, pinned, ChangeHandler(server, account), oauth,
                McpOAuthSettings.FlowLifetime + TimeSpan.FromSeconds(server.ConnectTimeoutSeconds)), token);
        }
        catch (Exception failure)
        {
            // Tokens the flow obtained are redacted too.
            var message = failure is McpException owned ? owned.Message : Describe(server, failure, [.. secrets, .. tokens.Secrets()]);
            tokens.Dispose();
            if (failure is OperationCanceledException && token.IsCancellationRequested) throw;
            await entry.Gate.WaitAsync(CancellationToken.None);
            try
            {
                if (entry.IsFor(server) && entry.Session is null)
                {
                    entry.State = McpStatus.NeedsAuth;
                    entry.Error = $"Sign-in to MCP server '{server.Name}' failed: {message}";
                    await RecordAsync(server, entry);
                }
            }
            finally { entry.Gate.Release(); }
            throw failure as McpException ?? new McpException("sign_in_failed", $"Sign-in to MCP server '{server.Name}' failed: {message}");
        }
        await entry.Gate.WaitAsync(CancellationToken.None);
        try
        {
            // The current configuration: the sign-in's own tokens advanced its generation.
            if (entry.Abandoned || await store.GetConfigAsync(server.Id, token) is not { } current || current.Revision != server.Revision
                || current.CredentialGeneration < server.CredentialGeneration)
                throw new McpException("revision_conflict", $"MCP server '{server.Name}' changed during sign-in. Sign in again.");
            // As for every consuming session: none opens behind an account's settlement.
            if (account is { } owner && !await AccountDirectory.IsActiveAsync(store.ConnectionString, owner, token))
                throw new McpException("account_inactive", "This account can no longer use MCP servers.");
            await CloseAsync(entry);
            Reset(entry, current);
            // The sign-in stored the account's tokens as its next generation: this session is that generation's.
            entry.AccountGeneration = account is { } signedIn ? await store.AccountGenerationAsync(server.Id, signedIn, token) : 0;
            entry.Credential = null;
            entry.Secrets = SecretsOf(entry, current, (await store.ReadOAuthAsync(server.Id, account, token))?.Credential.Secrets());
            entry.Tokens = tokens;
            entry.StepUpScope = null;
            Volatile.Write(ref installed, NoBrowser(entry, tokens));
            // The shared sign-in is an Administrator's discovery; an account's own publishes nothing.
            try { await InstallAsync(current, entry, session, approve: account is null, token); }
            catch (Exception failure) when (failure is not OperationCanceledException || !token.IsCancellationRequested)
            {
                entry.Error = Describe(current, failure, Redactions(entry));
                await CloseAsync(entry);
                entry.State = McpStatus.Error;
                await RecordAsync(current, entry);
                throw failure as McpException ?? new McpException("connect_failed", $"MCP server '{server.Name}': {entry.Error}");
            }
        }
        catch when (!ReferenceEquals(entry.Session, session))
        {
            // The sign-in connection was not installed: it closes with its token cache.
            await DisposeQuietlyAsync(session);
            tokens.Dispose();
            throw;
        }
        finally { entry.Gate.Release(); }
        // The shared credential's new generation closes every owner's sessions; an account's own sign-in replaced only its own.
        if (account is null) await InvalidateAsync(server.Id, consumersOnly: true);
        if (account is null) await CloseTestedAsync(server);
    }

    private static void Reset(Entry entry, McpServerConfig server)
    {
        if (!entry.IsFor(server)) entry.StepUpScope = null;
        entry.Revision = server.Revision;
        entry.CredentialGeneration = server.CredentialGeneration;
        entry.State = McpStatus.Unknown;
        entry.Error = null;
        entry.RetryAt = null;
        entry.Failures.Clear();
    }

    // A consuming owner's outcome stays in its entry: the shared row must not carry its errors (spec 9.3).
    private Task RecordAsync(McpServerConfig server, Entry entry) =>
        entry.Consumer is null ? RecordStatusAsync(server, entry.State, entry.Error) : Task.CompletedTask;

    private async Task RecordStatusAsync(McpServerConfig server, string status, string? error)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await store.RecordConnectionAsync(server.Id, server.Revision, status, error,
                null, null, null, discovery: false, timeout.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Recording MCP server {ServerId} status failed ({ErrorType})", server.Id, exception.GetType().Name);
        }
    }

    // Foreign failure text, one line, bounded, with every credential value removed.
    internal static string Describe(McpServerConfig server, Exception failure, IReadOnlyList<string> secrets)
    {
        var text = failure switch
        {
            McpException owned => owned.Message,
            GuardedConnectionException guarded => Guarded(server, guarded),
            _ when GuardedConnectionException.Find(failure) is { } guarded => Guarded(server, guarded),
            _ when McpFailure.IsUnauthorized(failure) => "the server refused the request as unauthorized (HTTP 401/403). " + (server.PerAccount
                ? server.AuthKind == McpAuthKinds.OAuth ? "Sign in again in Account → MCP servers." : "Check your credential in Account → MCP servers."
                : server.AuthKind == McpAuthKinds.OAuth ? "An Administrator can sign in again." : "An Administrator can check the saved credential."),
            McpHttp.RefusedException refused => refused.Message,
            _ when failure.InnerException is McpHttp.RefusedException refused => refused.Message,
            OperationCanceledException or TimeoutException => $"no response within {server.ConnectTimeoutSeconds} s.",
            _ => failure.Message
        };
        foreach (var secret in secrets.OrderByDescending(value => value.Length))
            text = text.Replace(secret, "[redacted]", StringComparison.Ordinal);
        return McpText.Line(text, 500);
    }

    private static string Guarded(McpServerConfig server, GuardedConnectionException failure) => failure.Failure switch
    {
        GuardedConnectionFailure.BlockedDestination => server.AllowPrivateNetwork
            ? "the host resolves to an address outside the public internet and the allowed private ranges (link-local, multicast and reserved addresses are always refused; plain http reaches only private addresses)."
            : "the host resolves to a private, loopback or otherwise non-public address. Enable 'Allow private network address' for a LAN server.",
        GuardedConnectionFailure.DnsFailed or GuardedConnectionFailure.NoAddress => "the host name could not be resolved.",
        _ => $"the connection failed ({failure.SocketError})."
    };

    /// <summary>
    /// An Administrator's Refresh: re-lists the server's tools, prompts and resource counts on the discovery
    /// session and publishes them. No consuming owner's session is involved.
    /// </summary>
    /// <param name="administrator">The Administrator asking: on a per-account server the listing is read with their own credential.</param>
    internal async Task<McpStore.ReconcileOutcome> RefreshAsync(McpServerConfig server, Guid administrator, CancellationToken token)
    {
        if (server.PerAccount) return await DiscoverWithOwnCredentialAsync(server, administrator, token);
        try
        {
            var (session, entry) = await AcquireAsync(server, null, token, approve: true);
            return await RefreshAsync(server, session, entry, token);
        }
        finally { await CloseTestedAsync(server); }
    }

    // A server that is off has no standing connection: a test, a refresh or a sign-in there connects once.
    private Task CloseTestedAsync(McpServerConfig server) => server.Enabled ? Task.CompletedTask : AbandonAsync((null, server.Id));

    private async Task<McpStore.ReconcileOutcome> RefreshAsync(McpServerConfig server, IMcpSession session, Entry entry, CancellationToken token)
    {
        try
        {
            using var listing = ListingDeadline(server, token);
            var tools = await session.ListToolsAsync(listing.Token);
            var outcome = await store.ReconcileToolsAsync(server.Id, server.Revision, tools, listing.Token, session.Features);
            await DiscoverAsync(server, session, listing.Token);
            return outcome;
        }
        catch (Exception failure) when (failure is not McpException && (failure is not OperationCanceledException || !token.IsCancellationRequested))
        {
            throw new McpException("list_failed", $"MCP server '{server.Name}' could not list its tools: {Describe(server, failure, Redactions(entry))}");
        }
    }

    // Only the discovery session acts on a list-change notification; an owner's session takes none (and so opens no listen stream).
    private Func<ValueTask>? ChangeHandler(McpServerConfig server, Guid? consumer) =>
        consumer is null && !server.PerAccount ? () => QueueRefresh(server) : null;

    private ValueTask QueueRefresh(McpServerConfig server)
    {
        if (!entries.TryGetValue((null, server.Id), out var entry) || Interlocked.Exchange(ref entry.RefreshQueued, 1) == 1)
            return ValueTask.CompletedTask;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ListChangeDebounce, clock);
                Interlocked.Exchange(ref entry.RefreshQueued, 0);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(server.ConnectTimeoutSeconds));
                if (await store.GetConfigAsync(server.Id, timeout.Token) is { } current && current.Revision == server.Revision)
                {
                    var (session, _) = await AcquireAsync(current, null, timeout.Token);
                    // Unasked: changes wait for review and new tools are held back (spec 9.3).
                    var tools = await session.ListToolsAsync(timeout.Token);
                    await store.ReconcileToolsAsync(current.Id, current.Revision, tools, timeout.Token, approve: false);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("MCP server {ServerId} tool list refresh after a change notification failed ({ErrorType})",
                        server.Id, exception.GetType().Name);
            }
        });
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Calls a tool with the server's call timeout. Progress notifications restart that timeout,
    /// but a call never runs longer than <see cref="HarnessProviderLimits.MaxRequestTimeoutSeconds"/>.
    /// </summary>
    internal async Task<McpCallResult> CallAsync(McpServerConfig server, Guid consumer, string toolName, JsonElement arguments,
        Action<McpProgress>? progress, IMcpElicitor? elicitor, CancellationToken token)
    {
        var idle = TimeSpan.FromSeconds(server.CallTimeoutSeconds);
        return await RequestAsync(server, consumer, async (session, inactivity, linked) =>
        {
            // Waiting for the owner's answer to an elicitation is not server inactivity.
            var waiting = 0;
            void Restart()
            {
                try { inactivity.CancelAfter(Volatile.Read(ref waiting) > 0 ? Timeout.InfiniteTimeSpan : idle); }
                catch (ObjectDisposedException) { }
            }
            var reporter = new ProgressReporter(update =>
            {
                Restart();
                progress?.Invoke(update);
            });
            var paused = elicitor is null ? null : new PausingElicitor(elicitor, linked, () =>
            {
                Interlocked.Increment(ref waiting);
                Restart();
            }, () =>
            {
                Interlocked.Decrement(ref waiting);
                Restart();
            });
            return await session.CallToolAsync(toolName, arguments, reporter, paused, linked);
        }, idle, token);
    }

    /// <summary>
    /// One request other than a tool call (prompts/get, resources/read and list, completion/complete)
    /// on the consuming owner's session, under the same in-flight limit, within <paramref name="timeout"/>
    /// (no progress), and with the same failure classes as <see cref="CallAsync"/>.
    /// </summary>
    internal Task<T> RequestAsync<T>(McpServerConfig server, Guid consumer, Func<IMcpSession, CancellationToken, Task<T>> operation, TimeSpan timeout,
        CancellationToken token) => RequestAsync(server, consumer, (session, _, linked) => operation(session, linked), timeout, token);

    private async Task<T> RequestAsync<T>(McpServerConfig server, Guid consumer,
        Func<IMcpSession, CancellationTokenSource, CancellationToken, Task<T>> operation, TimeSpan idle, CancellationToken token)
    {
        IMcpSession session;
        Entry entry;
        CancellationToken lifetime;
        while (true)
        {
            (session, entry) = await AcquireAsync(server, consumer, token);
            if (!await entry.Calls.WaitAsync(idle, token))
                throw new McpException("server_busy",
                    $"MCP server '{server.Name}' already has {MaxConcurrentCalls} calls in flight; nothing was sent. Retry after they finish.");
            // The session may have closed while this call waited for its turn. Nothing was sent, so the call takes the
            // current one instead of reporting an uncertain outcome. A close clears the session before it cancels the
            // lifetime, so the lifetime read while the session is still there is the one its close cancels.
            lifetime = Volatile.Read(ref entry.Lifetime).Token;
            if (ReferenceEquals(Volatile.Read(ref entry.Session), session) && !entry.Abandoned) break;
            entry.Calls.Release();
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(HarnessProviderLimits.MaxRequestTimeoutSeconds));
            using var inactivity = new CancellationTokenSource(idle, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, inactivity.Token, lifetime);
            try
            {
                return await operation(session, inactivity, linked.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested
                && (inactivity.IsCancellationRequested || deadline.IsCancellationRequested))
            {
                throw new McpCallTimeoutException(inactivity.IsCancellationRequested
                    ? $"no result or progress within {Math.Ceiling(idle.TotalSeconds):0} s"
                    : $"the call exceeded the {HarnessProviderLimits.MaxRequestTimeoutSeconds} s maximum");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // Neither limit fired: the connection was closed under the call (the server changed or was removed).
                throw new McpCallInterruptedException("the connection closed during the call", protocolError: false);
            }
        }
        catch (Exception failure) when (McpFailure.SignInRequired(failure) is { } required)
        {
            // The server refused the request and wants a browser sign-in. A step-up (403
            // insufficient_scope) remembers the scope it asked for and keeps the connection for other
            // tools; a sign-in it no longer accepts closes the connection, so nothing more is sent
            // until an Administrator signs in again. Either way it stays this owner's session state.
            string reason;
            if (required.StepUp)
            {
                if (required.Scope is { Length: > 0 } scope) entry.StepUpScope = scope;
                reason = required.Scope is { Length: > 0 } ? StepUpPrompt(server, required.Scope) : SignInPrompt(server);
                if (entry.Consumer is null) await RecordStatusAsync(server, McpStatus.NeedsAuth, reason);
            }
            else reason = await SignInRefusedAsync(server, entry, session);
            throw new McpCallRefusedException("needs_auth", $"{reason} The server refused the request, so nothing ran.");
        }
        catch (Exception failure) when (failure is not (OperationCanceledException or McpCallTimeoutException or McpCallInterruptedException or McpException))
        {
            var protocolError = McpFailure.IsProtocolError(failure);
            // A broken connection is replaced on next use; a JSON-RPC error leaves it healthy.
            if (!protocolError) await DropAsync(entry, session);
            // The call may have reached the server: report it as uncertain, never retry it.
            throw new McpCallInterruptedException(Describe(server, failure, Redactions(entry)), protocolError);
        }
        finally { entry.Calls.Release(); }
    }

    private sealed class ProgressReporter(Action<McpProgress> report) : IProgress<McpProgress>
    {
        public void Report(McpProgress value) => report(value);
    }

    // A request ends with its call: a legacy elicitation/create arrives with the session's token, so
    // the call's own token (run cancellation, the hard maximum) is linked in.
    private sealed class PausingElicitor(IMcpElicitor inner, CancellationToken call, Action pause, Action resume) : IMcpElicitor
    {
        public async Task<McpElicitationResponse> ElicitAsync(McpElicitationRequest request, CancellationToken token)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, call);
            pause();
            try { return await inner.ElicitAsync(request, linked.Token); }
            finally { resume(); }
        }
    }

    /// <summary>
    /// An Administrator's Test: clears the discovery session's backoff and failed state and opens it now,
    /// publishing its listing as it is installed.
    /// </summary>
    /// <param name="administrator">The Administrator asking: on a per-account server the test uses their own credential.</param>
    internal async Task TestAsync(McpServerConfig server, Guid administrator, CancellationToken token)
    {
        if (server.PerAccount) await DiscoverWithOwnCredentialAsync(server, administrator, token);
        else
        {
            try { await AcquireAsync(server, null, token, force: true, approve: true); }
            finally { await CloseTestedAsync(server); }
        }
    }

    /// <summary>
    /// An Administrator's Test or Refresh of a per-account server: one connection made with that Administrator's own
    /// credential, which lists and publishes the server's tools, prompts and counts and then closes. There is no
    /// standing discovery session, because no credential belongs to nobody; an Administrator who has not entered their
    /// own is told to, and the server is not contacted. The outcome is the instance's status.
    /// </summary>
    private async Task<McpStore.ReconcileOutcome> DiscoverWithOwnCredentialAsync(McpServerConfig server, Guid administrator, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        // Outside the table: nothing else can reach this connection or its credential. Its diagnostics are an Administrator's.
        var entry = new Entry(null);
        Reset(entry, server);
        var contacted = false;
        try
        {
            if (!await AccountDirectory.IsActiveAsync(store.ConnectionString, administrator, token))
                throw new McpException("account_inactive", "This account can no longer use MCP servers.");
            McpOAuthOptions? oauth = null;
            if (server.AuthKind == McpAuthKinds.OAuth)
            {
                var stored = (await store.ReadOAuthAsync(server.Id, administrator, token))?.Credential;
                if (stored?.Tokens is null) throw OwnCredentialNeeded(server);
                entry.Secrets = stored.Secrets().ToArray();
                oauth = await OAuthOptionsAsync(server, entry, stored.Client, administrator, token);
            }
            else
            {
                entry.Credential = await store.ReadAccountCredentialAsync(server.Id, administrator, token) ?? throw OwnCredentialNeeded(server);
                entry.Secrets = entry.Credential.Secrets().ToArray();
            }
            if (await store.GetConfigAsync(server.Id, token) is not { } current || current.Revision != server.Revision
                || current.CredentialGeneration != server.CredentialGeneration)
                throw RevisionConflict(server);
            contacted = true;
            var session = await ConnectAsync(server, entry, oauth, null, token, probe: true);
            try
            {
                using var listing = ListingDeadline(server, token);
                var tools = await session.ListToolsAsync(listing.Token);
                var outcome = await store.ReconcileToolsAsync(server.Id, server.Revision, tools, listing.Token, session.Features);
                await DiscoverAsync(server, session, listing.Token);
                await store.RecordConnectionAsync(server.Id, server.Revision, McpStatus.Connected, null,
                    session.ProtocolVersion, session.ServerInfo, session.Instructions, discovery: true, token, session.Features);
                // What this Administrator's own credential just listed is also their own account's listing.
                IReadOnlyList<McpAdvertisedPrompt> prompts = session.Features.Prompts
                    ? (await ListAllAsync(cursor => session.ListPromptsAsync(cursor, listing.Token), McpStore.MaxPromptsPerServer)).Items : [];
                await store.RecordAccountListingAsync(server.Id, administrator, await store.AccountGenerationAsync(server.Id, administrator, listing.Token),
                    McpAccountListing.Of(server.Name, tools, prompts, session.Instructions), listing.Token);
                return outcome;
            }
            finally { await DisposeQuietlyAsync(session); }
        }
        catch (Exception failure) when (contacted && failure is not McpException { Code: "revision_conflict" }
            && (failure is not OperationCanceledException || !token.IsCancellationRequested))
        {
            var message = McpFailure.SignInRequired(failure) is not null ? SignInNotAccepted(server) : Describe(server, failure, Redactions(entry));
            await RecordStatusAsync(server, McpStatus.Error, message);
            throw failure as McpException ?? new McpException("connect_failed", $"MCP server '{server.Name}': {message}");
        }
        finally { Interlocked.Exchange(ref entry.Tokens, null)?.Dispose(); }
    }

    private static McpException OwnCredentialNeeded(McpServerConfig server) => new("needs_auth",
        $"MCP server '{server.Name}' uses per-account credentials, so it is tested with your own: "
        + $"{(server.AuthKind == McpAuthKinds.OAuth ? "sign in" : "enter your credential")} in Account → MCP servers first.");

    /// <summary>
    /// A consuming owner's own recovery (<c>/mcp reconnect</c>): clears only its session's backoff and failed state
    /// and opens a fresh connection under the current configuration. It reaches no other owner, no credential and
    /// no registry fact (spec 9.3, AC98).
    /// </summary>
    internal async Task ReconnectAsync(McpServerConfig server, Guid consumer, CancellationToken token) =>
        await AcquireAsync(server, consumer, token, force: true);

    /// <summary>
    /// Closes the sessions of a server's old configuration, for every owner, after it was changed or removed
    /// or its credential replaced. A call in flight on one ends as interrupted, with its uncertain receipt.
    /// </summary>
    internal Task InvalidateAsync(Guid serverId, bool consumersOnly = false) =>
        EndAsync((consumer, server) => server == serverId && !(consumersOnly && consumer is null));

    /// <summary>
    /// Retires a server's sessions after an Administrator switched it off or on and changed nothing else: a call in flight
    /// ends as it would have, nothing new starts on them, and each closes behind its last call.
    /// </summary>
    internal void Switched(Guid serverId)
    {
        foreach (var (key, entry) in entries.Where(item => item.Key.Server == serverId).ToArray())
        {
            // In this table before it leaves the other, so what ends a session at once (EndAsync) finds it in one of them.
            finishing[entry] = serverId;
            if (entries.TryRemove(KeyValuePair.Create(key, entry)))
            {
                entry.Abandoned = true;
                _ = Task.Run(() => FinishAsync(entry));
            }
            else finishing.TryRemove(entry, out _);
        }
    }

    // Each call has its own time limit, so this ends.
    private async Task FinishAsync(Entry entry)
    {
        for (var free = 0; free < MaxConcurrentCalls; free++) await entry.Calls.WaitAsync();
        await EndAsync(entry);
        // Who waited for a turn starts over.
        entry.Calls.Release(MaxConcurrentCalls);
        finishing.TryRemove(entry, out _);
    }

    /// <summary>
    /// Ends the sessions this owner consumes when the account loses its authority (spec 16.3). The discovery session and
    /// other owners' sessions are untouched. A call in flight ends as interrupted, with its uncertain receipt.
    /// </summary>
    internal Task CloseOwnerAsync(Guid owner) => EndAsync((consumer, _) => consumer == owner);

    /// <summary>
    /// Ends one owner's session with one server, after that owner's own credential for it was entered, replaced, removed
    /// or signed out (a per-account server): the next use connects with what is stored now, or is told to sign in.
    /// </summary>
    internal Task CloseOwnerServerAsync(Guid owner, Guid serverId) => EndAsync((consumer, server) => consumer == owner && server == serverId);

    private async Task EndAsync(Func<Guid?, Guid, bool> selects)
    {
        foreach (var key in entries.Keys.Where(key => selects(key.Consumer, key.Server)).ToArray()) await AbandonAsync(key);
        foreach (var (entry, _) in finishing.Where(item => selects(item.Key.Consumer, item.Value)).ToArray()) await EndAsync(entry);
    }

    private Task AbandonAsync((Guid? Consumer, Guid Server) key) =>
        entries.TryRemove(key, out var entry) ? EndAsync(entry) : Task.CompletedTask;

    private async Task EndAsync(Entry entry)
    {
        await entry.Gate.WaitAsync();
        try
        {
            entry.Abandoned = true;
            await CloseAsync(entry);
        }
        finally { entry.Gate.Release(); }
    }

    // An established connection's saved sign-in was refused: the connection closes and it
    // needs a sign-in (AcquireAsync then refuses without contacting the server).
    private async Task<string> SignInRefusedAsync(McpServerConfig server, Entry entry, IMcpSession session)
    {
        await entry.Gate.WaitAsync(CancellationToken.None);
        try
        {
            if (!ReferenceEquals(entry.Session, session)) return SignInPrompt(server);
            await CloseAsync(entry);
            entry.State = McpStatus.NeedsAuth;
            entry.Error = SignInNotAccepted(server);
            await RecordAsync(server, entry);
            return entry.Error;
        }
        finally { entry.Gate.Release(); }
    }

    private static string SignInNotAccepted(McpServerConfig server) => server.PerAccount
        ? $"MCP server '{server.Name}' did not accept your saved {(server.AuthKind == McpAuthKinds.OAuth ? "sign-in" : "credential")}. Enter it again in Account → MCP servers."
        : $"MCP server '{server.Name}' did not accept the saved sign-in. An Administrator can sign in again in Settings → MCP servers.";

    private async Task DropAsync(Entry entry, IMcpSession session)
    {
        await entry.Gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(entry.Session, session)) return;
            await CloseAsync(entry);
            entry.State = McpStatus.Unknown;
        }
        finally { entry.Gate.Release(); }
    }

    private async Task CloseAsync(Entry entry)
    {
        var session = Interlocked.Exchange(ref entry.Session, null);
        await Interlocked.Exchange(ref entry.Lifetime, new CancellationTokenSource()).CancelAsync();
        Interlocked.Exchange(ref entry.Tokens, null)?.Dispose();
        if (session is not null) await DisposeQuietlyAsync(session);
    }

    private async Task DisposeQuietlyAsync(IMcpSession session)
    {
        // Bounded: ending a wire session asks the server, and closing one owner's or a whole configuration's
        // sessions must not wait on it. A close past the bound finishes by itself.
        try { await session.DisposeAsync().AsTask().WaitAsync(CloseTimeout); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug("Closing an MCP connection failed ({ErrorType})", exception.GetType().Name);
        }
    }

    // Listing a new or refreshed connection's tools, prompts and resources is bounded by the server's
    // connect timeout: a server that stalls or pages without end fails the listing instead of holding
    // the connection's gate.
    private static CancellationTokenSource ListingDeadline(McpServerConfig server, CancellationToken token)
    {
        var listing = CancellationTokenSource.CreateLinkedTokenSource(token);
        listing.CancelAfter(TimeSpan.FromSeconds(server.ConnectTimeoutSeconds));
        return listing;
    }

    // The credential values to remove from this connection's diagnostics, including tokens its cache
    // obtained after the connection started (a refresh or a sign-in).
    private static IReadOnlyList<string> Redactions(Entry entry) => [.. entry.Secrets, .. entry.Tokens?.Secrets() ?? []];

    public async ValueTask DisposeAsync()
    {
        Volatile.Write(ref disposed, 1);
        await EndAsync((_, _) => true);
    }
}

/// <summary>The server refused a request before running it (for example, it needs a sign-in).</summary>
internal sealed class McpCallRefusedException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}

/// <summary>A call that ran out of time; it may have had effects on the server.</summary>
internal sealed class McpCallTimeoutException(string reason) : Exception(reason);

/// <summary>A call whose connection or protocol exchange failed; it may have had effects on the server.</summary>
internal sealed class McpCallInterruptedException(string reason, bool protocolError) : Exception(reason)
{
    /// <summary>The server answered with a JSON-RPC error: it received the call.</summary>
    internal bool ProtocolError { get; } = protocolError;
}
