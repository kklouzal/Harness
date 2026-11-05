using System.Collections.Concurrent;
using Npgsql;

/// <summary>
/// Live authority for in-flight authenticated requests, including streams and downloads. Each request's
/// <c>RequestAborted</c> is linked to a handle here, so an account or session change made by this
/// server stops further controlled delivery before the change is acknowledged. A monitor rechecks
/// durable state at most five seconds apart, covering changes made outside this process; a failed
/// recheck closes the affected work instead of extending cached permission.
/// </summary>
internal sealed class AccountAuthorityRegistry(IAccountAuthorityObserver? observer = null)
{
    internal sealed record Handle(Guid SessionId, Guid UserId, CancellationTokenSource Cancellation);

    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<Handle, byte>> _bySession = new();
    private long _invalidations;

    /// <summary>
    /// Advances before every invalidation walks the handles. A request reads this before it reads durable authority, and
    /// compares it after it registers: unchanged proves no revoke fell between the read and the registration (spec 16.2).
    /// </summary>
    internal long InvalidationSequence => Volatile.Read(ref _invalidations);

    internal Handle Register(Guid sessionId, Guid userId)
    {
        var handle = new Handle(sessionId, userId, new CancellationTokenSource());
        var set = _bySession.GetOrAdd(sessionId, static _ => new ConcurrentDictionary<Handle, byte>());
        set[handle] = 0;
        return handle;
    }

    internal void Unregister(Handle handle)
    {
        if (_bySession.TryGetValue(handle.SessionId, out var set))
        {
            set.TryRemove(handle, out _);
            if (set.IsEmpty) _bySession.TryRemove(new KeyValuePair<Guid, ConcurrentDictionary<Handle, byte>>(handle.SessionId, set));
        }
        handle.Cancellation.Dispose();
    }

    internal void InvalidateSession(Guid sessionId)
    {
        Interlocked.Increment(ref _invalidations);
        observer?.SessionEnded(sessionId);
        if (_bySession.TryGetValue(sessionId, out var set))
            foreach (var handle in set.Keys) Cancel(handle);
    }

    internal void InvalidateUser(Guid userId, Guid? exceptSession = null)
    {
        Interlocked.Increment(ref _invalidations);
        observer?.AccountSessionsEnded(userId, exceptSession);
        foreach (var (sessionId, set) in _bySession)
        {
            if (sessionId == exceptSession) continue;
            foreach (var handle in set.Keys)
                if (handle.UserId == userId) Cancel(handle);
        }
    }

    internal IReadOnlyList<Guid> LiveSessions() => _bySession.Keys.ToArray();

    // A failed recheck closes delivery without proving any session ended, so observers are not told.
    internal void InvalidateAll()
    {
        Interlocked.Increment(ref _invalidations);
        foreach (var set in _bySession.Values)
            foreach (var handle in set.Keys) Cancel(handle);
    }

    private static void Cancel(Handle handle)
    {
        try { handle.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { /* The request already finished. */ }
    }
}

/// <summary>What else ends with a browser session. Called synchronously by the invalidation, so it must not block.</summary>
internal interface IAccountAuthorityObserver
{
    void SessionEnded(Guid sessionId);
    void AccountSessionsEnded(Guid userId, Guid? exceptSession);
}

internal sealed class AccountAuthorityMonitor(
    IConfiguration configuration,
    AccountAuthorityRegistry registry,
    TimeProvider timeProvider,
    ILogger<AccountAuthorityMonitor> logger) : BackgroundService
{
    internal static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(4);
    private string _connectionString => ConfigurationValue.Required(
        configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(RecheckInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            var live = registry.LiveSessions();
            if (live.Count == 0) continue;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                deadline.CancelAfter(RecheckInterval / 2);
                foreach (var ended in await SessionAuthorityCheck.ReadEndedAsync(_connectionString, live, timeProvider.GetUtcNow(), deadline.Token))
                    registry.InvalidateSession(ended);
            }
            catch (Exception exception) when (exception is NpgsqlException or TimeoutException or OperationCanceledException && !stoppingToken.IsCancellationRequested)
            {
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
