using Npgsql;

internal sealed class ChannelVoiceActivityWakeSignal : CoalescingWakeSignal;

/// <summary>Writes the Cloak bot's activity state in one server (CloakRuntimeHost).</summary>
internal interface ICloakBotStateWriter
{
    Task SetBotStateAsync(Guid accountId, string scopeId, bool thinking, int ttlSeconds, CancellationToken cancellationToken);
}

/// <summary>
/// Shows "Thinking…" on the Cloak bot's member row and voice tile (SDK activity state) in a
/// server while a voice turn there is being worked on: from admission until its spoken reply has
/// finished playing (docs/channels.md, "Voice activity state"). Level-triggered from durable state
/// every second: a server is busy while a voice-origin run is queued or running, while its reply
/// waits for its voice outbox row, or while that row is queued or playing. The state is written with
/// a <see cref="TtlSeconds"/> expiry and refreshed every <see cref="RefreshInterval"/>, so a stop or
/// crash of this worker, the bridge or the server clears it on its own. Presentation only: a failed
/// write never affects a turn.
/// </summary>
internal sealed class ChannelVoiceActivityWorker(
    IConfiguration configuration,
    ICloakBotStateWriter cloak,
    ChannelVoiceActivityWakeSignal wakeSignal,
    DatabaseInitializationReadiness readiness,
    TimeProvider timeProvider,
    ILogger<ChannelVoiceActivityWorker> logger,
    ChannelVoiceActivityLog? activityLog = null) : BackgroundService
{
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);
    private long? _prunedAt;
    internal const int TtlSeconds = 45;
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    // A finished turn whose reply never gets a voice outbox row (a succeeded run without any
    // assistant text) stops counting as busy after this long.
    private const int PendingReplySeconds = 60;
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    // Key -> GetTimestamp() of the last successful "thinking" write.
    private readonly Dictionary<Target, long> _shown = [];
    private readonly Dictionary<Target, Retry> _retries = [];
    private readonly OwnerRotation _rotation = new();

    internal sealed record Target(Guid AccountId, string ScopeId);
    private sealed record Retry(bool Thinking, int Failures, long FailedAt, TimeSpan Delay);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ReconcileOnceAsync(stoppingToken);
                    // The voice activity log keeps 30 days; old rows go in bounded batches each hour.
                    if (activityLog is not null
                        && (_prunedAt is not { } prunedAt || timeProvider.GetElapsedTime(prunedAt) >= PruneInterval))
                    {
                        _prunedAt = timeProvider.GetTimestamp();
                        while (await activityLog.PruneAsync(stoppingToken) > 0 && !stoppingToken.IsCancellationRequested) { }
                    }
                }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Voice activity state reconciliation storage failed; retrying");
                }
                // A state that is shown is renewed and cleared on time; with none, there is only a new turn to wait for.
                await wakeSignal.WaitAsync(_shown.Count + _retries.Count > 0 ? PollInterval : wakeSignal.Idle(PollInterval), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task ReconcileOnceAsync(CancellationToken cancellationToken)
    {
        var busy = await ReadBusyAsync(cancellationToken);
        foreach (var target in busy)
            if (!_shown.TryGetValue(target, out var shownAt)
                || timeProvider.GetElapsedTime(shownAt) >= RefreshInterval)
                await WriteAsync(target, thinking: true, cancellationToken);
        foreach (var target in _shown.Keys.Where(target => !busy.Contains(target)).ToArray())
            await WriteAsync(target, thinking: false, cancellationToken);
        foreach (var target in _retries.Keys.Where(target => !busy.Contains(target) && !_shown.ContainsKey(target)).ToArray())
            _retries.Remove(target);
    }

    private async Task WriteAsync(Target target, bool thinking, CancellationToken cancellationToken)
    {
        if (_retries.TryGetValue(target, out var retry) && retry.Thinking == thinking
            && timeProvider.GetElapsedTime(retry.FailedAt) < retry.Delay) return;
        try
        {
            await cloak.SetBotStateAsync(target.AccountId, target.ScopeId, thinking, TtlSeconds, cancellationToken);
            _retries.Remove(target);
            if (thinking) _shown[target] = timeProvider.GetTimestamp();
            else _shown.Remove(target);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A clear that cannot be written is dropped: the state expires within its TTL anyway.
            if (!thinking) _shown.Remove(target);
            var failures = retry is not null && retry.Thinking == thinking ? retry.Failures + 1 : 1;
            _retries[target] = new(thinking, failures, timeProvider.GetTimestamp(),
                TimeSpan.FromSeconds(Math.Min(300, 1 << Math.Min(failures - 1, 8))));
            if (failures == 1 && logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(exception,
                    "Voice activity state for account {AccountId} server {ScopeId} could not be {Action}",
                    target.AccountId, target.ScopeId, thinking ? "shown" : "cleared");
        }
    }

    private async Task<HashSet<Target>> ReadBusyAsync(CancellationToken cancellationToken)
    {
        const string sql = """
            WITH busy AS (
                SELECT e.owner_user_id, e.account_id, e.native_scope_id
                FROM runs r
                INNER JOIN channel_inbound_events e
                  ON e.id=r.channel_origin_event_id AND e.owner_user_id=r.owner_user_id
                WHERE r.owner_user_id=@owner AND r.status IN ('queued','running')
                  AND e.channel_mode='voice' AND e.native_scope_id IS NOT NULL
                UNION
                SELECT e.owner_user_id, e.account_id, e.native_scope_id
                FROM runs r
                INNER JOIN channel_inbound_events e
                  ON e.id=r.channel_origin_event_id AND e.owner_user_id=r.owner_user_id
                WHERE r.owner_user_id=@owner AND r.status IN ('succeeded','failed')
                  AND r.completed_at > clock_timestamp() - make_interval(secs => @pending_reply_seconds)
                  AND r.transcript_hidden_by IS NULL
                  AND e.channel_mode='voice' AND e.status='admitted' AND e.native_scope_id IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM channel_voice_outbox o WHERE o.source_run_id=r.id)
                UNION
                SELECT o.owner_user_id, o.account_id, o.native_scope_id
                FROM channel_voice_outbox o
                WHERE o.owner_user_id=@owner AND o.status IN ('queued','playing') AND o.native_scope_id IS NOT NULL
            )
            SELECT DISTINCT b.account_id, b.native_scope_id
            FROM busy b
            INNER JOIN channel_accounts a
              ON a.id=b.account_id
            WHERE a.type='cloak' AND a.enabled
              AND a.authentication_state IN ('not_required','authenticated');
            """;
        var result = new HashSet<Target>();
        foreach (var owner in await _rotation.ScanAsync(_connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("pending_reply_seconds", PendingReplySeconds);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                result.Add(new(reader.GetGuid(0), reader.GetString(1)));
        }
        return result;
    }
}
