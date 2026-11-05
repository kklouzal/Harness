using System.Collections.Concurrent;
using System.Text.Json;

/// <summary>
/// Holds the Harness server process's MCP connections (docs/mcp.md#connections): at most one per
/// owner and server, started lazily on first use, Test or Reconnect, and replaced when the server's
/// configuration revision changes. Each connection lists the server's tools when it opens (the
/// listing is reconciled into the pinned registry) and again on list-change notifications. A failed
/// connect is retried after an exponential backoff (1, 2, 4, 8 s); five failures within ten minutes
/// mark the server failed until the owner reconnects it (a configuration refusal before the server is
/// contacted is not a failure). Calls never retry: a call whose connection
/// breaks has an uncertain outcome. An <c>oauth</c> server connects only with stored tokens (its
/// connection refreshes them through <see cref="McpOAuthTokenCache"/>); when the server needs a
/// browser sign-in the connection stops and the server reports <c>sign_in_required</c> until
/// <see cref="SignInAsync"/> installs a signed-in connection (docs/mcp.md#oauth).
/// </summary>
internal sealed class McpConnectionManager(McpStore store, IMcpClientFactory factory, TimeProvider clock,
    ILogger<McpConnectionManager> logger, McpOAuthSettings oauthSettings, McpOAuthRefreshGates refreshGates) : IAsyncDisposable
{
    internal const int FailureLimit = 5;
    internal static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(10);
    internal const int MaxConcurrentCalls = 8;
    private static readonly TimeSpan ListChangeDebounce = TimeSpan.FromMilliseconds(250);
    private readonly ConcurrentDictionary<(Guid Owner, Guid Server), Entry> entries = new();

    private sealed class Entry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly SemaphoreSlim Calls = new(MaxConcurrentCalls, MaxConcurrentCalls);
        internal readonly List<DateTimeOffset> Failures = [];
        internal IMcpSession? Session;
        internal long Revision;
        internal string State = McpStatus.Unknown;
        internal string? Error;
        internal DateTimeOffset? RetryAt;
        internal int RefreshQueued;
        internal McpStaticCredential? Credential;
        // Values redacted from this connection's diagnostics (static credential or OAuth secrets).
        internal IReadOnlyList<string> Secrets = [];
        internal McpOAuthTokenCache? Tokens;
        // The scope an established OAuth connection was refused for (step-up); a sign-in adds it.
        internal string? StepUpScope;
    }

    /// <summary>The live state when this process has one, otherwise the last persisted state.</summary>
    internal (string Status, string? Error) Status(McpServerRow row)
    {
        var server = row.Config;
        var live = entries.TryGetValue((server.OwnerUserId, server.Id), out var entry) && entry.Revision == server.Revision
            ? entry : null;
        if (server.AuthKind == McpAuthKinds.OAuth)
        {
            if (!row.Credential.HasToken)
                return (McpStatus.NeedsAuth, live is { State: McpStatus.NeedsAuth, Error: { } reason } ? reason : SignInPrompt(server));
            if (live?.StepUpScope is { } scope) return (McpStatus.NeedsAuth, StepUpPrompt(server, scope));
        }
        return live is not null && live.State != McpStatus.Unknown ? (live.State, live.Error) : (row.LastStatus, row.LastError);
    }

    private static string SignInPrompt(McpServerConfig server) =>
        $"Sign in to MCP server '{server.Name}' in Settings → MCP servers.";

    private static string StepUpPrompt(McpServerConfig server, string scope) =>
        $"MCP server '{server.Name}' needs additional permission ({TextBounds.BoundDiagnostic(scope, 300)}). Sign in again in Settings → MCP servers to grant it.";

    /// <summary>The scope a step-up sign-in must add, when an established connection was refused for one.</summary>
    internal string? StepUpScope(McpServerConfig server) =>
        entries.TryGetValue((server.OwnerUserId, server.Id), out var entry) && entry.Revision == server.Revision ? entry.StepUpScope : null;

    /// <summary>An open session for this configuration (with its entry), connecting when needed.</summary>
    private async Task<(IMcpSession Session, Entry Entry)> AcquireAsync(McpServerConfig server, CancellationToken token, bool force = false)
    {
        var entry = entries.GetOrAdd((server.OwnerUserId, server.Id), _ => new Entry());
        await entry.Gate.WaitAsync(token);
        try
        {
            if (entry.Session is { } open && entry.Revision == server.Revision && !open.Completion.IsCompleted && !force)
                return (open, entry);
            // A caller that read the configuration before a change must not replace the newer connection.
            if (server.Revision < entry.Revision) throw RevisionConflict(server);
            await CloseAsync(entry);
            if (entry.Revision != server.Revision) Reset(entry, server.Revision);
            var now = clock.GetUtcNow();
            // Until the owner signs in, an OAuth server is not contacted.
            if (entry.State == McpStatus.NeedsAuth && !force)
                throw new McpException("needs_auth", entry.Error ?? SignInPrompt(server));
            if (!force)
            {
                if (entry.State == McpStatus.Failed)
                    throw new McpException("server_failed",
                        $"MCP server '{server.Name}' failed {FailureLimit} times within ten minutes and is paused. " +
                        $"Reconnect it in Settings → MCP servers or with /mcp reconnect {server.Name}. Last error: {entry.Error}");
                if (entry.RetryAt is { } retry && retry > now)
                    throw new McpException("connect_failed",
                        $"MCP server '{server.Name}' is unavailable; the next connection attempt is in {Math.Ceiling((retry - now).TotalSeconds):0} s. Last error: {entry.Error}");
            }
            else Reset(entry, server.Revision);
            entry.State = McpStatus.Connecting;
            var contacted = false;
            try
            {
                entry.Credential = server.AuthKind is McpAuthKinds.Headers or McpAuthKinds.Bearer
                    ? await store.ReadCredentialAsync(server.OwnerUserId, server.Id, token) : null;
                entry.Secrets = entry.Credential?.Secrets().ToArray() ?? [];
                if (server.AuthKind is McpAuthKinds.Headers or McpAuthKinds.Bearer && entry.Credential is null)
                    throw new McpException("invalid_credential",
                        $"MCP server '{server.Name}' uses {server.AuthKind} authentication but has no saved credential. Add it in Settings → MCP servers.");
                McpOAuthOptions? oauth = null;
                if (server.AuthKind == McpAuthKinds.OAuth)
                {
                    var stored = (await store.ReadOAuthAsync(server.OwnerUserId, server.Id, token))?.Credential;
                    if (stored?.Tokens is null) throw new McpSignInRequiredException(null, stepUp: false);
                    entry.Secrets = stored.Secrets().ToArray();
                    oauth = await OAuthOptionsAsync(server, entry, stored.Client, token);
                }
                // The credential belongs to this revision only if the server did not change meanwhile
                // (a change replaces both in one transaction): never send one revision's credential to another's URL.
                if (await store.GetConfigAsync(server.OwnerUserId, server.Id, token) is not { } current || current.Revision != server.Revision)
                    throw RevisionConflict(server);
                contacted = true;
                var session = await ConnectAsync(server, entry, oauth, null, token);
                try { await InstallAsync(server, entry, session, token); }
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
                // Not a connection failure: no backoff, no attempts until the owner signs in.
                await CloseAsync(entry);
                entry.State = McpStatus.NeedsAuth;
                entry.Error = McpFailure.SignInRequired(failure)!.StepUp || entry.Secrets.Count > 0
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

    private static McpException RevisionConflict(McpServerConfig server) =>
        new("revision_conflict", $"MCP server '{server.Name}' changed while it was being used; nothing was sent. Retry with its current settings.");

    // Lists and reconciles the tools of a new connection and makes it the server's connection. The
    // caller closes a connection that this does not install.
    private async Task InstallAsync(McpServerConfig server, Entry entry, IMcpSession session, CancellationToken token)
    {
        using (var listing = ListingDeadline(server, token))
        {
            var tools = await session.ListToolsAsync(listing.Token);
            await store.ReconcileToolsAsync(server.OwnerUserId, server.Id, server.Revision, tools, listing.Token, session.Features);
            await DiscoverAsync(server, session, listing.Token);
        }
        entry.Session = session;
        entry.State = McpStatus.Connected;
        entry.Error = null;
        entry.RetryAt = null;
        entry.Failures.Clear();
        await store.RecordConnectionAsync(server.OwnerUserId, server.Id, server.Revision, McpStatus.Connected, null,
            session.ProtocolVersion, session.ServerInfo, session.Instructions, discovery: true, token, session.Features);
    }

    internal const int MaxListPages = 20;
    internal const int MaxCountedResources = 1_000;
    internal const int MaxCountedTemplates = 200;

    // Prompts and resource counts are listed with the tools (connect, Refresh, list-change
    // notifications). A server that fails to list them keeps its last recorded listing: its tools
    // stay usable, and the next listing tries again.
    private async Task DiscoverAsync(McpServerConfig server, IMcpSession session, CancellationToken token)
    {
        var features = session.Features;
        if (await TryListAsync(server, "prompts", async () => features.Prompts
                ? (await ListAllAsync(cursor => session.ListPromptsAsync(cursor, token), McpStore.MaxPromptsPerServer + 1)).Items
                : null, token) is var (listed, prompts) && listed)
            await store.ReconcilePromptsAsync(server.OwnerUserId, server.Id, server.Revision, prompts, token);
        // Without the capability the counts are cleared, so they never describe a capability the server lacks.
        if (await TryListAsync(server, "resources", async () =>
            {
                if (!features.Resources) return null;
                var resources = await ListAllAsync(cursor => session.ListResourcesAsync(cursor, token), MaxCountedResources);
                var templates = await ListAllAsync(cursor => session.ListResourceTemplatesAsync(cursor, token), MaxCountedTemplates);
                return new McpResourceCounts(resources.Items.Count, templates.Items.Count, resources.Complete && templates.Complete);
            }, token) is var (counted, counts) && counted)
            await store.RecordResourceCountsAsync(server.OwnerUserId, server.Id, server.Revision, counts, token);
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
    // (no server/discover probe); if that fails the next attempt probes again.
    private async Task<IMcpSession> ConnectAsync(McpServerConfig server, Entry entry, McpOAuthOptions? oauth,
        TimeSpan? initializationTimeout, CancellationToken token)
    {
        var pinned = server.ProtocolEra is { } era && era != "2026-07-28" && entry.Failures.Count == 0 ? era : null;
        var request = new McpConnectRequest(server, entry.Credential, pinned, () => QueueRefresh(server), oauth, initializationTimeout);
        return await factory.ConnectAsync(request, token);
    }

    // A stored-token connection: it refreshes through the cache and never opens a browser. When the
    // SDK needs one, the expired tokens it could not refresh are invalidated and the connect (or,
    // on an established connection, the call: a step-up) stops with McpSignInRequiredException.
    private async Task<McpOAuthOptions> OAuthOptionsAsync(McpServerConfig server, Entry entry, McpOAuthClient? client,
        CancellationToken token)
    {
        var (redirect, unavailable) = await oauthSettings.RedirectAsync(token);
        if (redirect is null) throw new McpException("needs_auth", $"MCP server '{server.Name}': {unavailable}");
        var tokens = new McpOAuthTokenCache(store, refreshGates, server.OwnerUserId, server.Id, forceAuthorization: false);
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
    /// <paramref name="authorize"/>) and, once it is connected, makes it the server's connection.
    /// The previous connection keeps serving calls meanwhile. Scopes a step-up asked for are added.
    /// </summary>
    internal async Task SignInAsync(McpServerConfig server, Func<McpAuthorizationRequest, CancellationToken, Task<McpAuthorizationResponse>> authorize,
        Uri redirect, CancellationToken token)
    {
        var entry = entries.GetOrAdd((server.OwnerUserId, server.Id), _ => new Entry());
        var stored = (await store.ReadOAuthAsync(server.OwnerUserId, server.Id, token))?.Credential;
        var stepUp = entry.Revision == server.Revision ? entry.StepUpScope : null;
        var tokens = new McpOAuthTokenCache(store, refreshGates, server.OwnerUserId, server.Id, forceAuthorization: true);
        // The browser step belongs to the sign-in; once installed, the connection never opens one.
        Func<McpAuthorizationRequest, CancellationToken, Task<McpAuthorizationResponse>>? installed = null;
        var oauth = new McpOAuthOptions(redirect, stored?.Client, oauthSettings.ClientMetadataUrl, tokens,
            (request, cancellation) => (Volatile.Read(ref installed) ?? authorize)(request, cancellation),
            scopes => stepUp is null ? scopes
                : (scopes ?? []).Union(stepUp.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal).ToArray());
        IMcpSession session;
        var secrets = stored?.Secrets().ToArray() ?? [];
        try
        {
            var pinned = server.ProtocolEra is { } era && era != "2026-07-28" ? era : null;
            session = await factory.ConnectAsync(new(server, null, pinned, () => QueueRefresh(server), oauth,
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
                if (entry.Revision == server.Revision && entry.Session is null)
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
            if (await store.GetConfigAsync(server.OwnerUserId, server.Id, token) is not { } current || current.Revision != server.Revision)
                throw new McpException("revision_conflict", $"MCP server '{server.Name}' changed during sign-in. Sign in again.");
            await CloseAsync(entry);
            Reset(entry, server.Revision);
            entry.Credential = null;
            entry.Secrets = (await store.ReadOAuthAsync(server.OwnerUserId, server.Id, token))?.Credential.Secrets().ToArray() ?? [];
            entry.Tokens = tokens;
            entry.StepUpScope = null;
            Volatile.Write(ref installed, NoBrowser(entry, tokens));
            try { await InstallAsync(server, entry, session, token); }
            catch (Exception failure) when (failure is not OperationCanceledException || !token.IsCancellationRequested)
            {
                entry.Error = Describe(server, failure, Redactions(entry));
                await CloseAsync(entry);
                entry.State = McpStatus.Error;
                await RecordAsync(server, entry);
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
    }

    private static void Reset(Entry entry, long revision)
    {
        if (entry.Revision != revision) entry.StepUpScope = null;
        entry.Revision = revision;
        entry.State = McpStatus.Unknown;
        entry.Error = null;
        entry.RetryAt = null;
        entry.Failures.Clear();
    }

    private Task RecordAsync(McpServerConfig server, Entry entry) => RecordStatusAsync(server, entry.State, entry.Error);

    private async Task RecordStatusAsync(McpServerConfig server, string status, string? error)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await store.RecordConnectionAsync(server.OwnerUserId, server.Id, server.Revision, status, error,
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
            _ when McpFailure.IsUnauthorized(failure) => server.AuthKind == McpAuthKinds.OAuth
                ? "the server refused the request as unauthorized (HTTP 401/403). Sign in again."
                : "the server refused the request as unauthorized (HTTP 401/403). Check the saved credential.",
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

    /// <summary>Re-lists the server's tools (and prompts and resource counts) on its connection and reconciles them.</summary>
    internal async Task<McpStore.ReconcileOutcome> RefreshAsync(McpServerConfig server, CancellationToken token)
    {
        var (session, entry) = await AcquireAsync(server, token);
        try
        {
            using var listing = ListingDeadline(server, token);
            var tools = await session.ListToolsAsync(listing.Token);
            var outcome = await store.ReconcileToolsAsync(server.OwnerUserId, server.Id, server.Revision, tools, listing.Token, session.Features);
            await DiscoverAsync(server, session, listing.Token);
            return outcome;
        }
        catch (Exception failure) when (failure is not McpException && (failure is not OperationCanceledException || !token.IsCancellationRequested))
        {
            throw new McpException("list_failed", $"MCP server '{server.Name}' could not list its tools: {Describe(server, failure, Redactions(entry))}");
        }
    }

    private ValueTask QueueRefresh(McpServerConfig server)
    {
        if (!entries.TryGetValue((server.OwnerUserId, server.Id), out var entry) || Interlocked.Exchange(ref entry.RefreshQueued, 1) == 1)
            return ValueTask.CompletedTask;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ListChangeDebounce, clock);
                Interlocked.Exchange(ref entry.RefreshQueued, 0);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(server.ConnectTimeoutSeconds));
                if (await store.GetConfigAsync(server.OwnerUserId, server.Id, timeout.Token) is { } current && current.Revision == server.Revision)
                    await RefreshAsync(current, timeout.Token);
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
    internal async Task<McpCallResult> CallAsync(McpServerConfig server, string toolName, JsonElement arguments,
        Action<McpProgress>? progress, IMcpElicitor? elicitor, CancellationToken token)
    {
        var idle = TimeSpan.FromSeconds(server.CallTimeoutSeconds);
        return await RequestAsync(server, async (session, inactivity, linked) =>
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
    /// on the server's connection, under the same in-flight limit, within <paramref name="timeout"/>
    /// (no progress), and with the same failure classes as <see cref="CallAsync"/>.
    /// </summary>
    internal Task<T> RequestAsync<T>(McpServerConfig server, Func<IMcpSession, CancellationToken, Task<T>> operation, TimeSpan timeout,
        CancellationToken token) => RequestAsync(server, (session, _, linked) => operation(session, linked), timeout, token);

    private async Task<T> RequestAsync<T>(McpServerConfig server,
        Func<IMcpSession, CancellationTokenSource, CancellationToken, Task<T>> operation, TimeSpan idle, CancellationToken token)
    {
        var (session, entry) = await AcquireAsync(server, token);
        if (!await entry.Calls.WaitAsync(idle, token))
            throw new McpException("server_busy",
                $"MCP server '{server.Name}' already has {MaxConcurrentCalls} calls in flight; nothing was sent. Retry after they finish.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(HarnessProviderLimits.MaxRequestTimeoutSeconds));
            using var inactivity = new CancellationTokenSource(idle, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, inactivity.Token);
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
            // until the owner signs in again.
            string reason;
            if (required.StepUp)
            {
                if (required.Scope is { Length: > 0 } scope) entry.StepUpScope = scope;
                reason = required.Scope is { Length: > 0 } ? StepUpPrompt(server, required.Scope) : SignInPrompt(server);
                await RecordStatusAsync(server, McpStatus.NeedsAuth, reason);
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
    /// Clears backoff and the failed state and opens a fresh connection now (Test and Reconnect); the
    /// new connection's listing is reconciled as it is installed.
    /// </summary>
    internal async Task<IMcpSession> ReconnectAsync(McpServerConfig server, CancellationToken token) =>
        (await AcquireAsync(server, token, force: true)).Session;

    /// <summary>Closes a connection after its server was changed or deleted.</summary>
    internal async Task InvalidateAsync(Guid owner, Guid serverId)
    {
        if (!entries.TryRemove((owner, serverId), out var entry)) return;
        await entry.Gate.WaitAsync();
        try { await CloseAsync(entry); }
        finally { entry.Gate.Release(); }
    }

    // An established connection's saved sign-in was refused: the connection closes and the server
    // needs a sign-in (AcquireAsync then refuses without contacting it).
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

    private static string SignInNotAccepted(McpServerConfig server) =>
        $"MCP server '{server.Name}' did not accept the saved sign-in. Sign in again in Settings → MCP servers.";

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
        Interlocked.Exchange(ref entry.Tokens, null)?.Dispose();
        if (session is not null) await DisposeQuietlyAsync(session);
    }

    private async Task DisposeQuietlyAsync(IMcpSession session)
    {
        try { await session.DisposeAsync(); }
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

    /// <summary>Ends every live session this owner holds, when the account loses its authority (spec 16.3).</summary>
    internal async Task CloseOwnerAsync(Guid owner)
    {
        foreach (var key in entries.Keys.Where(key => key.Owner == owner).ToArray()) await InvalidateAsync(key.Owner, key.Server);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var key in entries.Keys.ToArray()) await InvalidateAsync(key.Owner, key.Server);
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
