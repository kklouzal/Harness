using Npgsql;

internal sealed class ChannelActivityWakeSignal : CoalescingWakeSignal;

// LastProviderActivityTimestamp is a TimeProvider.GetTimestamp() reading: provider silence is an
// elapsed interval on the monotonic clock, which a wall-clock step cannot shorten or extend.
internal sealed record LiveRunActivity(
    bool ProviderAwaiting,
    long? LastProviderActivityTimestamp,
    bool Responding,
    int ActiveSubagentCount);

// Only provider silence and subagent membership are volatile. Runs, tools,
// compactions, and channel delivery remain durable PostgreSQL state.
internal sealed class RunActivityTracker(
    ChannelActivityWakeSignal wakeSignal,
    TimeProvider timeProvider)
{
    private const int MaxActiveSubagents = 1_000;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];

    internal void BeginProviderTurn(Guid runId)
    {
        lock (_gate)
        {
            var entry = GetOrAdd(runId);
            entry.ProviderAwaiting = true;
            entry.LastProviderActivityTimestamp = timeProvider.GetTimestamp();
            entry.Responding = false;
        }
        wakeSignal.Signal();
    }

    // Called for every streamed delta and response read. Only progress that can change what the activity
    // worker shows wakes it (each wake is a full reconciliation pass): a new or newly awaiting turn, the
    // first response, or progress after a silence that may already show as a provider delay. Progress
    // within ChannelActivityWorker.MinimumProviderDelaySeconds of the previous progress cannot end a delay,
    // since none can have begun; the worker's own refresh still observes the silence that starts one.
    internal void ProviderProgress(Guid runId, bool responding = false)
    {
        bool changed;
        lock (_gate)
        {
            var now = timeProvider.GetTimestamp();
            changed = !_entries.TryGetValue(runId, out var entry);
            if (changed) _entries.Add(runId, entry = new());
            changed |= !entry!.ProviderAwaiting || responding && !entry.Responding
                || entry.LastProviderActivityTimestamp is not { } previous
                || timeProvider.GetElapsedTime(previous, now).TotalSeconds >= ChannelActivityWorker.MinimumProviderDelaySeconds;
            entry.ProviderAwaiting = true;
            entry.LastProviderActivityTimestamp = now;
            if (responding) entry.Responding = true;
        }
        if (changed) wakeSignal.Signal();
    }

    internal void EndProviderTurn(Guid runId)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(runId, out var entry))
                entry.ProviderAwaiting = false;
        }
        wakeSignal.Signal();
    }

    internal void MarkResponding(Guid runId)
    {
        lock (_gate) GetOrAdd(runId).Responding = true;
        wakeSignal.Signal();
    }

    internal void ContextCheckpointCompleted(Guid runId)
    {
        lock (_gate)
        {
            // The next invocation starts a fresh native thread. Membership from
            // the retired thread must not survive in this continuing Harness run.
            if (_entries.TryGetValue(runId, out var entry))
                entry.ActiveSubagents.Clear();
        }
        wakeSignal.Signal();
    }

    internal void ApplySubagent(Guid runId, HarnessSubagentActivity activity)
    {
        ArgumentNullException.ThrowIfNull(activity);
        if (string.IsNullOrWhiteSpace(activity.SubagentId)
            || activity.SubagentId.Length > 500
            || activity.SubagentId != activity.SubagentId.Trim())
            throw new ProviderProtocolException(
                "Provider returned an invalid subagent identifier.");
        lock (_gate)
        {
            var entry = GetOrAdd(runId);
            if (activity.Kind == HarnessSubagentActivityKind.Started)
            {
                if (!entry.ActiveSubagents.Contains(activity.SubagentId)
                    && entry.ActiveSubagents.Count >= MaxActiveSubagents)
                    throw new ProviderProtocolException(
                        "Provider returned too many active subagents.");
                entry.ActiveSubagents.Add(activity.SubagentId);
            }
            else if (activity.Kind == HarnessSubagentActivityKind.Stopped)
                entry.ActiveSubagents.Remove(activity.SubagentId);
            else
                throw new ProviderProtocolException(
                    "Provider returned an unknown subagent activity kind.");
            entry.LastProviderActivityTimestamp = timeProvider.GetTimestamp();
        }
        wakeSignal.Signal();
    }

    internal LiveRunActivity Read(Guid runId)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(runId, out var entry)
                ? new(entry.ProviderAwaiting, entry.LastProviderActivityTimestamp,
                    entry.Responding, entry.ActiveSubagents.Count)
                : new(false, null, false, 0);
        }
    }

    internal void Complete(Guid runId)
    {
        lock (_gate) _entries.Remove(runId);
        wakeSignal.Signal();
    }

    private Entry GetOrAdd(Guid runId)
    {
        if (!_entries.TryGetValue(runId, out var entry))
            _entries.Add(runId, entry = new());
        return entry;
    }

    private sealed class Entry
    {
        internal bool ProviderAwaiting;
        internal long? LastProviderActivityTimestamp;
        internal bool Responding;
        internal HashSet<string> ActiveSubagents { get; } = new(StringComparer.Ordinal);
    }
}

internal sealed record ChannelActivityProjection(
    Guid EventId,
    Guid? RunId,
    Guid OwnerUserId,
    ChannelAccountContext Account,
    ChannelActivityTarget Target,
    string RunStatus,
    bool HasActiveTools,
    bool IsCompacting,
    string? DeliveryStatus);

internal sealed class ChannelActivityWorker(
    IConfiguration configuration,
    ChannelAdapterCatalog adapters,
    RunActivityTracker liveActivity,
    ChannelActivityWakeSignal wakeSignal,
    DatabaseInitializationReadiness readiness,
    TimeProvider timeProvider,
    ILogger<ChannelActivityWorker> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);
    internal const int MinimumProviderDelaySeconds = 5;
    // With the 1, 2, 4 … 60 s backoff this is about five minutes of attempts.
    internal const int MaxCleanupFailures = 10;
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly TimeSpan _providerDelay = ReadProviderDelay(configuration);
    private readonly Dictionary<Guid, ChannelTurnActivity> _applied = [];
    private readonly Dictionary<Guid, ActivityRetry> _retries = [];
    private readonly OwnerRotation _rotation = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await ReconcileOnceAsync(stoppingToken); }
                catch (Exception exception) when (
                    exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception,
                            "Channel activity reconciliation storage failed; retrying");
                }
                // A reaction that is shown or to be retried follows its turn; with none, there is only a new turn to wait for.
                await wakeSignal.WaitAsync(_applied.Count + _retries.Count > 0 ? RefreshInterval : wakeSignal.Idle(RefreshInterval), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task ReconcileOnceAsync(CancellationToken cancellationToken)
    {
        var projections = await ReadProjectionsAsync(cancellationToken);
        var currentIds = projections.Select(item => item.EventId).ToHashSet();
        foreach (var stale in _applied.Keys.Where(id => !currentIds.Contains(id)).ToArray())
            _applied.Remove(stale);
        foreach (var stale in _retries.Keys.Where(id => !currentIds.Contains(id)).ToArray())
            _retries.Remove(stale);

        foreach (var projection in projections)
        {
            if (!adapters.TryResolveCapability<IChannelOutboundReactionsCapability>(
                    projection.Account.Type, out var capability)
                || capability is null)
            {
                await MarkCleanAsync(projection, cancellationToken);
                _applied.Remove(projection.EventId);
                _retries.Remove(projection.EventId);
                continue;
            }

            var desired = DesiredActivity(projection);
            if (_applied.TryGetValue(projection.EventId, out var previous)
                && previous == desired) continue;
            if (_retries.TryGetValue(projection.EventId, out var retry)
                && retry.Activity == desired
                && timeProvider.GetElapsedTime(retry.FailedAt) < retry.Delay) continue;

            if (desired.Phase is not null || desired.IsProviderDelayed
                || desired.ActiveSubagentCount > 0)
                await MarkCleanupRequiredAsync(projection, cancellationToken);

            try
            {
                await capability.SetTurnActivityAsync(
                    projection.Account, projection.Target, desired, cancellationToken);
                _retries.Remove(projection.EventId);
                _applied[projection.EventId] = desired;
                if (desired == ChannelTurnActivity.None)
                {
                    await MarkCleanAsync(projection, cancellationToken);
                    _applied.Remove(projection.EventId);
                }
            }
            catch (ChannelActivityNotRecoverableException exception)
            {
                _retries.Remove(projection.EventId);
                _applied[projection.EventId] = desired;
                if (desired == ChannelTurnActivity.None)
                {
                    await MarkCleanAsync(projection, cancellationToken);
                    _applied.Remove(projection.EventId);
                }
                if (logger.IsEnabled(LogLevel.Information))
                    logger.LogInformation(exception,
                        "Channel activity for inbound event {EventId} cannot be recovered",
                        projection.EventId);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                var failures = _retries.TryGetValue(projection.EventId, out retry)
                               && retry.Activity == desired
                    ? retry.FailureCount + 1 : 1;
                // Clearing a finished turn's reaction is bounded: a channel that keeps refusing it (production 2026-11-14:
                // Cloak "server error" on two messages, retried every minute for hours and again after each restart) is
                // given up and recorded clean, so it is not retried forever. Live phases keep retrying while their run lasts.
                if (desired == ChannelTurnActivity.None && failures >= MaxCleanupFailures)
                {
                    _retries.Remove(projection.EventId);
                    await MarkCleanAsync(projection, cancellationToken);
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception,
                            "Channel activity for inbound event {EventId} was not cleared after {Failures} attempts; given up",
                            projection.EventId, failures);
                    continue;
                }
                var retryDelay = TimeSpan.FromSeconds(
                    Math.Min(60, 1 << Math.Min(failures - 1, 6)));
                _retries[projection.EventId] = new(
                    desired, failures, timeProvider.GetTimestamp(), retryDelay);
                // Activity reactions are presentation only. They never change turn,
                // tool, compaction, or delivery outcomes.
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception,
                        "Channel activity for inbound event {EventId} could not be updated",
                        projection.EventId);
            }
        }
    }

    internal ChannelTurnActivity DesiredActivity(ChannelActivityProjection projection)
    {
        var live = projection.RunId is { } runId
            ? liveActivity.Read(runId)
            : new LiveRunActivity(false, null, false, 0);
        ChannelTurnPhase? phase = projection.RunStatus switch
        {
            "queued" => ChannelTurnPhase.Seen,
            "running" when projection.IsCompacting => ChannelTurnPhase.Compacting,
            "running" when projection.HasActiveTools => ChannelTurnPhase.UsingTools,
            "running" when live.Responding => ChannelTurnPhase.Responding,
            "running" => ChannelTurnPhase.Thinking,
            "cancelled" => null,
            _ when projection.DeliveryStatus is null or "queued" or "sending" =>
                ChannelTurnPhase.Responding,
            _ => null
        };
        var delayed = (phase is ChannelTurnPhase.Thinking or ChannelTurnPhase.Responding)
                      && live.ProviderAwaiting
                      && live.LastProviderActivityTimestamp is { } last
                      && timeProvider.GetElapsedTime(last) >= _providerDelay;
        return phase is null && !delayed && live.ActiveSubagentCount == 0
            ? ChannelTurnActivity.None
            : new(phase, delayed, live.ActiveSubagentCount);
    }

    private async Task<IReadOnlyList<ChannelActivityProjection>> ReadProjectionsAsync(
        CancellationToken cancellationToken)
    {
        // Settled events are never deleted, so this pass, which runs at least once a second, starts from the few that can
        // still show or need something: an active run, a reply not yet sent, or a reaction to clear. A finished run whose
        // reply is not there yet needs no reaction of its own; one it already shows stays until the reply is sent.
        const string sql = """
            WITH candidate AS (
                SELECT r.channel_origin_event_id AS id FROM runs r
                WHERE r.owner_user_id=@owner AND r.status IN ('queued','running') AND r.channel_origin_event_id IS NOT NULL
                UNION
                SELECT o.source_event_id FROM channel_outbox o
                WHERE o.owner_user_id=@owner AND o.status IN ('queued','sending') AND o.source_run_id IS NOT NULL
                UNION
                SELECT pending.id FROM channel_inbound_events pending
                WHERE pending.owner_user_id=@owner AND pending.activity_reaction_cleanup_required
            )
            SELECT e.id, projection.id,
                   a.id, a.state_namespace, a.type, a.configuration::text,
                   e.conversation_kind, e.native_scope_id,
                   e.native_conversation_id, e.native_thread_id,
                   e.native_user_id, e.native_message_id, e.native_group_id,
                   e.occurred_at, COALESCE(projection.status, 'cancelled'),
                   COALESCE(projection.has_active_tools, FALSE),
                   COALESCE(projection.is_compacting, FALSE),
                   projection.delivery_status
            FROM candidate
            INNER JOIN channel_inbound_events e
              ON e.id=candidate.id
            INNER JOIN channel_accounts a
              ON a.id=e.account_id
            LEFT JOIN LATERAL (
                SELECT r.id, r.status,
                       EXISTS (
                           SELECT 1 FROM tool_executions t
                           WHERE t.run_id=r.id
                             AND t.owner_user_id=r.owner_user_id
                             AND t.status IN ('pending','running'))
                           AS has_active_tools,
                       EXISTS (
                           SELECT 1 FROM conversation_compactions cc
                           WHERE cc.trigger_run_id=r.id
                             AND cc.owner_user_id=r.owner_user_id
                             AND cc.status='pending')
                           AS is_compacting,
                       delivery.status AS delivery_status
                FROM runs r
                LEFT JOIN LATERAL (
                    SELECT o.id, o.status
                    FROM channel_outbox o
                    WHERE o.source_run_id=r.id
                    ORDER BY o.created_at DESC, o.id DESC
                    LIMIT 1
                ) delivery ON TRUE
                WHERE r.channel_origin_event_id=e.id
                  AND r.owner_user_id=e.owner_user_id
                ORDER BY CASE
                             WHEN r.status IN ('queued','running') THEN 0
                             WHEN r.status IN ('succeeded','failed')
                                  AND delivery.id IS NULL THEN 1
                             WHEN delivery.status IN ('queued','sending') THEN 2
                             ELSE 3
                         END,
                         r.created_at DESC, r.id DESC
                LIMIT 1
            ) projection ON TRUE
            WHERE e.owner_user_id=@owner
              AND e.kind='message' AND e.channel_mode='text'
              AND ((e.status='admitted' AND projection.id IS NOT NULL
                    AND (projection.status IN ('queued','running')
                         OR e.activity_reaction_cleanup_required
                         OR projection.delivery_status IN ('queued','sending')))
                   OR (e.status IN ('ignored','failed')
                       AND e.activity_reaction_cleanup_required))
              AND a.enabled
              AND a.authentication_state IN ('not_required','authenticated')
            ORDER BY e.created_at, e.id;
            """;
        var result = new List<ChannelActivityProjection>();
        foreach (var owner in await _rotation.ScanAsync(_connectionString, cancellationToken))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var eventId = reader.GetGuid(0);
                var account = new ChannelAccountContext(
                    reader.GetGuid(2), reader.GetGuid(3), reader.GetString(4),
                    ChannelConfiguration.Parse(reader.GetString(5)));
                var target = new ChannelActivityTarget(
                    reader.GetString(6),
                    new(reader.IsDBNull(7) ? null : reader.GetString(7),
                        reader.GetString(8),
                        reader.IsDBNull(9) ? null : reader.GetString(9)),
                    reader.GetString(10), reader.GetString(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12),
                    reader.IsDBNull(13) ? null : reader.GetDateTime(13));
                result.Add(new(eventId, reader.IsDBNull(1) ? null : reader.GetGuid(1), owner, account, target,
                    reader.GetString(14), reader.GetBoolean(15), reader.GetBoolean(16),
                    reader.IsDBNull(17) ? null : reader.GetString(17)));
            }
        }
        return result;
    }

    private async Task MarkCleanupRequiredAsync(ChannelActivityProjection projection, CancellationToken cancellationToken) =>
        await SetCleanupRequiredAsync(projection, true, cancellationToken);

    private async Task MarkCleanAsync(ChannelActivityProjection projection, CancellationToken cancellationToken) =>
        await SetCleanupRequiredAsync(projection, false, cancellationToken);

    private async Task SetCleanupRequiredAsync(
        ChannelActivityProjection projection,
        bool required,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE channel_inbound_events
            SET activity_reaction_cleanup_required=@required,
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner
              AND activity_reaction_cleanup_required IS DISTINCT FROM @required;
            """;
        var owner = projection.OwnerUserId;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken);
        await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
        command.Parameters.AddWithValue("id", projection.EventId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("required", required);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static TimeSpan ReadProviderDelay(IConfiguration configuration)
    {
        var value = configuration["Channels:Activity:ProviderDelaySeconds"] ?? "20";
        if (!int.TryParse(value, out var seconds) || seconds is < MinimumProviderDelaySeconds or > 300)
            throw new InvalidOperationException(
                "Configuration 'Channels:Activity:ProviderDelaySeconds' must be an integer from 5 to 300.");
        return TimeSpan.FromSeconds(seconds);
    }

    // FailedAt is a TimeProvider.GetTimestamp() reading; the backoff is elapsed time.
    private sealed record ActivityRetry(
        ChannelTurnActivity Activity,
        int FailureCount,
        long FailedAt,
        TimeSpan Delay);
}
