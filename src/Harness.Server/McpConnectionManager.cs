using System.Collections.Concurrent;
using System.Text.Json;

/// <summary>
/// Holds the Harness server process's MCP connections (docs/mcp.md#connections): at most one per
/// owner and server, started lazily on first use, Test or Reconnect, and replaced when the server's
/// configuration revision changes. Each connection lists the server's tools when it opens (the
/// listing is reconciled into the pinned registry) and again on list-change notifications. A failed
/// connect is retried after an exponential backoff (1, 2, 4, 8 s); five failures within ten minutes
/// mark the server failed until the owner reconnects it. Calls never retry: a call whose connection
/// breaks has an uncertain outcome.
/// </summary>
internal sealed class McpConnectionManager(McpStore store, IMcpClientFactory factory, TimeProvider clock,
    ILogger<McpConnectionManager> logger) : IAsyncDisposable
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
    }

    /// <summary>The live state when this process has one, otherwise the last persisted state.</summary>
    internal (string Status, string? Error) Status(McpServerConfig server, string lastStatus, string? lastError)
    {
        if (server.AuthKind == McpAuthKinds.OAuth) return (McpStatus.NeedsAuth, OAuthPending);
        return entries.TryGetValue((server.OwnerUserId, server.Id), out var entry) && entry.Revision == server.Revision
               && entry.State != McpStatus.Unknown
            ? (entry.State, entry.Error)
            : (lastStatus, lastError);
    }

    internal const string OAuthPending = "OAuth sign-in is not available yet; use a bearer token or static headers.";

    /// <summary>An open session for this configuration, connecting when needed.</summary>
    internal async Task<IMcpSession> AcquireAsync(McpServerConfig server, CancellationToken token, bool force = false)
    {
        if (server.AuthKind == McpAuthKinds.OAuth) throw new McpException("needs_auth", $"MCP server '{server.Name}': {OAuthPending}");
        var entry = entries.GetOrAdd((server.OwnerUserId, server.Id), _ => new Entry());
        await entry.Gate.WaitAsync(token);
        try
        {
            if (entry.Session is { } open && entry.Revision == server.Revision && !open.Completion.IsCompleted && !force)
                return open;
            await CloseAsync(entry);
            if (entry.Revision != server.Revision) Reset(entry, server.Revision);
            var now = clock.GetUtcNow();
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
            try
            {
                entry.Credential = server.AuthKind is McpAuthKinds.Headers or McpAuthKinds.Bearer
                    ? await store.ReadCredentialAsync(server.OwnerUserId, server.Id, token) : null;
                if (server.AuthKind is McpAuthKinds.Headers or McpAuthKinds.Bearer && entry.Credential is null)
                    throw new McpException("invalid_credential",
                        $"MCP server '{server.Name}' uses {server.AuthKind} authentication but has no saved credential. Add it in Settings → MCP servers.");
                var session = await ConnectAsync(server, entry, token);
                var tools = await session.ListToolsAsync(token);
                await store.ReconcileToolsAsync(server.OwnerUserId, server.Id, server.Revision, tools, token, session.Features);
                await DiscoverAsync(server, session, token);
                entry.Session = session;
                entry.State = McpStatus.Connected;
                entry.Error = null;
                entry.RetryAt = null;
                entry.Failures.Clear();
                await store.RecordConnectionAsync(server.OwnerUserId, server.Id, server.Revision, McpStatus.Connected, null,
                    session.ProtocolVersion, session.ServerInfo, session.Instructions, discovery: true, token, session.Features);
                return session;
            }
            catch (Exception failure) when (failure is not OperationCanceledException || !token.IsCancellationRequested)
            {
                await CloseAsync(entry);
                var message = Describe(server, failure, entry.Credential);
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
    private async Task<IMcpSession> ConnectAsync(McpServerConfig server, Entry entry, CancellationToken token)
    {
        var pinned = server.ProtocolEra is { } era && era != "2026-07-28" && entry.Failures.Count == 0 ? era : null;
        var request = new McpConnectRequest(server, entry.Credential, pinned, () => QueueRefresh(server));
        return await factory.ConnectAsync(request, token);
    }

    private static void Reset(Entry entry, long revision)
    {
        entry.Revision = revision;
        entry.State = McpStatus.Unknown;
        entry.Error = null;
        entry.RetryAt = null;
        entry.Failures.Clear();
    }

    private async Task RecordAsync(McpServerConfig server, Entry entry)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await store.RecordConnectionAsync(server.OwnerUserId, server.Id, server.Revision, entry.State, entry.Error,
                null, null, null, discovery: false, timeout.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Recording MCP server {ServerId} status failed ({ErrorType})", server.Id, exception.GetType().Name);
        }
    }

    // Foreign failure text, one line, bounded, with every credential value removed.
    internal static string Describe(McpServerConfig server, Exception failure, McpStaticCredential? credential)
    {
        var text = failure switch
        {
            McpException owned => owned.Message,
            GuardedConnectionException guarded => Guarded(server, guarded),
            _ when GuardedConnectionException.Find(failure) is { } guarded => Guarded(server, guarded),
            _ when McpFailure.IsUnauthorized(failure) => "the server refused the request as unauthorized (HTTP 401/403). Check the saved credential.",
            McpHttp.RefusedException refused => refused.Message,
            _ when failure.InnerException is McpHttp.RefusedException refused => refused.Message,
            OperationCanceledException or TimeoutException => $"no response within {server.ConnectTimeoutSeconds} s.",
            _ => failure.Message
        };
        text = credential?.Redact(text) ?? text;
        return TextBounds.Ellipsize(new string(TextBounds.Repair(text).Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim(), 500);
    }

    private static string Guarded(McpServerConfig server, GuardedConnectionException failure) => failure.Failure switch
    {
        GuardedConnectionFailure.BlockedDestination => server.AllowPrivateNetwork
            ? "the host resolves to an address outside the public internet and the allowed private ranges (link-local, multicast and reserved addresses are always refused; plain http reaches only private addresses)."
            : "the host resolves to a private, loopback or otherwise non-public address. Enable 'Allow private network address' for a LAN server.",
        GuardedConnectionFailure.DnsFailed or GuardedConnectionFailure.NoAddress => "the host name could not be resolved.",
        _ => $"the connection failed ({failure.SocketError})."
    };

    /// <summary>Opens a fresh connection now, regardless of backoff or the failed state.</summary>
    internal async Task<(IMcpSession Session, IReadOnlyList<McpAdvertisedTool> Tools)> TestAsync(McpServerConfig server,
        CancellationToken token)
    {
        var session = await AcquireAsync(server, token, force: true);
        return (session, await session.ListToolsAsync(token));
    }

    /// <summary>Re-lists the server's tools (and prompts and resource counts) on its connection and reconciles them.</summary>
    internal async Task<McpStore.ReconcileOutcome> RefreshAsync(McpServerConfig server, CancellationToken token)
    {
        var session = await AcquireAsync(server, token);
        var entry = entries[(server.OwnerUserId, server.Id)];
        try
        {
            var tools = await session.ListToolsAsync(token);
            var outcome = await store.ReconcileToolsAsync(server.OwnerUserId, server.Id, server.Revision, tools, token, session.Features);
            await DiscoverAsync(server, session, token);
            return outcome;
        }
        catch (Exception failure) when (failure is not McpException && (failure is not OperationCanceledException || !token.IsCancellationRequested))
        {
            throw new McpException("list_failed", $"MCP server '{server.Name}' could not list its tools: {Describe(server, failure, entry.Credential)}");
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
        Action<McpProgress>? progress, CancellationToken token)
    {
        var idle = TimeSpan.FromSeconds(server.CallTimeoutSeconds);
        return await RequestAsync(server, async (session, inactivity, linked) =>
        {
            var reporter = new ProgressReporter(update =>
            {
                try { inactivity.CancelAfter(idle); } catch (ObjectDisposedException) { }
                progress?.Invoke(update);
            });
            return await session.CallToolAsync(toolName, arguments, reporter, linked);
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
        var session = await AcquireAsync(server, token);
        var entry = entries[(server.OwnerUserId, server.Id)];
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
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new McpCallTimeoutException(inactivity.IsCancellationRequested
                    ? $"no result or progress within {Math.Ceiling(idle.TotalSeconds):0} s"
                    : $"the call exceeded the {HarnessProviderLimits.MaxRequestTimeoutSeconds} s maximum");
            }
        }
        catch (Exception failure) when (failure is not (OperationCanceledException or McpCallTimeoutException or McpException))
        {
            var protocolError = McpFailure.IsProtocolError(failure);
            // A broken connection is replaced on next use; a JSON-RPC error leaves it healthy.
            if (!protocolError) await DropAsync(entry, session);
            // The call may have reached the server: report it as uncertain, never retry it.
            throw new McpCallInterruptedException(Describe(server, failure, entry.Credential), protocolError);
        }
        finally { entry.Calls.Release(); }
    }

    private sealed class ProgressReporter(Action<McpProgress> report) : IProgress<McpProgress>
    {
        public void Report(McpProgress value) => report(value);
    }

    /// <summary>Clears backoff and the failed state and opens a fresh connection.</summary>
    internal Task<IMcpSession> ReconnectAsync(McpServerConfig server, CancellationToken token) => AcquireAsync(server, token, force: true);

    /// <summary>Closes a connection after its server was changed or deleted.</summary>
    internal async Task InvalidateAsync(Guid owner, Guid serverId)
    {
        if (!entries.TryRemove((owner, serverId), out var entry)) return;
        await entry.Gate.WaitAsync();
        try { await CloseAsync(entry); }
        finally { entry.Gate.Release(); }
    }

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
        if (session is null) return;
        try { await session.DisposeAsync(); }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug("Closing an MCP connection failed ({ErrorType})", exception.GetType().Name);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var key in entries.Keys.ToArray()) await InvalidateAsync(key.Owner, key.Server);
    }
}

/// <summary>A call that ran out of time; it may have had effects on the server.</summary>
internal sealed class McpCallTimeoutException(string reason) : Exception(reason);

/// <summary>A call whose connection or protocol exchange failed; it may have had effects on the server.</summary>
internal sealed class McpCallInterruptedException(string reason, bool protocolError) : Exception(reason)
{
    /// <summary>The server answered with a JSON-RPC error: it received the call.</summary>
    internal bool ProtocolError { get; } = protocolError;
}
