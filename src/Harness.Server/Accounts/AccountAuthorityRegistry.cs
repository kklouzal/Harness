using System.Collections.Concurrent;
using Npgsql;

/// <summary>
/// Live authority for in-flight authenticated requests, including streams and downloads. Each request's
/// <c>RequestAborted</c> is linked to a handle here, so an account or session change made by this
/// server stops further controlled delivery before the change is acknowledged. A monitor rechecks
/// durable state at most five seconds apart, covering changes made outside this process; a failed
/// recheck closes the affected work instead of extending cached permission.
/// </summary>
internal sealed class AccountAuthorityRegistry(ILogger<AccountAuthorityRegistry>? logger = null)
{
    internal sealed record Handle(Guid SessionId, Guid UserId, CancellationTokenSource Cancellation);

    /// <summary>The request's own handle, for a request that ends its session and carries on as a new one (login).</summary>
    internal const string HandleItem = "Harness.AuthorityHandle";

    // Flat on purpose: a set per session has to be removed when empty, which can orphan a handle another request is adding
    // to it, and an orphan is a stream no revocation reaches. Invalidations are rare and live handles few.
    private readonly ConcurrentDictionary<Handle, byte> _handles = new();
    private long _invalidations;

    /// <summary>
    /// Advances before every invalidation walks the handles. A request reads this before it reads durable authority, and
    /// compares it after it registers: unchanged proves no revoke fell between the read and the registration (spec 16.2).
    /// </summary>
    internal long InvalidationSequence => Volatile.Read(ref _invalidations);

    internal Handle Register(Guid sessionId, Guid userId)
    {
        var handle = new Handle(sessionId, userId, new CancellationTokenSource());
        _handles[handle] = 0;
        return handle;
    }

    internal void Unregister(Handle handle)
    {
        _handles.TryRemove(handle, out _);
        handle.Cancellation.Dispose();
    }

    internal void InvalidateSession(Guid sessionId, Handle? except = null) =>
        Invalidate(handle => handle.SessionId == sessionId && !ReferenceEquals(handle, except));

    internal void InvalidateUser(Guid userId, Guid? exceptSession = null) =>
        Invalidate(handle => handle.UserId == userId && handle.SessionId != exceptSession);

    internal IReadOnlyList<Guid> LiveSessions() => _handles.Keys.Select(handle => handle.SessionId).Distinct().ToArray();

    internal void InvalidateAll() => Invalidate(static _ => true);

    private void Invalidate(Func<Handle, bool> matches)
    {
        Interlocked.Increment(ref _invalidations);
        var failed = 0;
        foreach (var handle in _handles.Keys)
        {
            if (!matches(handle)) continue;
            // The CTS is already cancelled if a callback throws. Continue fencing all the other requests.
            try { handle.Cancellation.Cancel(); }
            catch (ObjectDisposedException) { /* The request already finished. */ }
            catch (AggregateException) { failed++; }
        }
        if (failed > 0)
            logger?.LogWarning("Session invalidation encountered cancellation callback failures in {RequestCount} requests.", failed);
    }
}

internal sealed class AccountAuthorityMonitor(
    IConfiguration configuration,
    AccountAuthorityRegistry registry,
    TimeProvider timeProvider,
    ILogger<AccountAuthorityMonitor> logger) : BackgroundService
{
    // Spec 16.2: a change made elsewhere is caught, or delivery is fenced, within five seconds. A check starts at most this far
    // after the last one and is given up at its deadline, so the two together are that bound.
    internal static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan RecheckDeadline = TimeSpan.FromSeconds(2);
    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RecheckInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var live = registry.LiveSessions();
            if (live.Count == 0) continue;
            Task<IReadOnlyList<Guid>>? check = null;
            try
            {
                check = SessionAuthorityCheck.ReadEndedAsync(_connectionString, live, timeProvider.GetUtcNow(), stoppingToken);
                // The driver does not hear cancellation in every phase of opening a connection, so the deadline bounds the wait
                // itself. An abandoned read still ends, with its own connection and command timeouts.
                foreach (var ended in await check.WaitAsync(RecheckDeadline, timeProvider, stoppingToken))
                    registry.InvalidateSession(ended);
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException && !stoppingToken.IsCancellationRequested)
            {
                _ = check?.ContinueWith(static task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Session authority recheck failed; closing {Count} live session(s).", live.Count);
                registry.InvalidateAll();
            }
        }
    }
}

/// <summary>The durable half of a session's authority, for a recheck of sessions already admitted.</summary>
internal static class SessionAuthorityCheck
{
    internal static async Task<IReadOnlyList<Guid>> ReadEndedAsync(
        string connectionString, IReadOnlyList<Guid> sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(connectionString, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT wanted.id FROM unnest(@ids) AS wanted(id)
            WHERE NOT EXISTS (
                SELECT 1 FROM user_sessions s
                JOIN users u ON u.id = s.user_id
                JOIN user_credentials c ON c.user_id = u.id
                WHERE s.id = wanted.id AND s.revoked_at IS NULL AND s.absolute_expires_at > @now
                  AND s.last_interactive_at > @idle
                  AND s.security_stamp = c.security_stamp AND s.authorization_revision = u.authorization_revision
                  AND u.state = 'active')
            """, connection);
        command.Parameters.AddWithValue("ids", sessions.ToArray());
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("idle", now - AccountSessionLimits.IdleLifetime);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ended = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) ended.Add(reader.GetGuid(0));
        return ended;
    }
}
