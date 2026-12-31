using Npgsql;

internal sealed class DeviceJobWakeSignal : CoalescingWakeSignal;

internal sealed class UserNotificationWakeSignal : CoalescingWakeSignal;

/// <summary>What waits for a background worker, as <c>harness_background_work()</c> reports it.</summary>
[Flags]
internal enum BackgroundWork
{
    None = 0,
    ChannelRuns = 1,
    ChannelInbox = 2,
    ChannelOutbox = 4,
    ChannelVoiceOutbox = 8,
    ChannelTopology = 16,
    ReactionCleanup = 32,
    QueuedRuns = 64,
    QueuedJobs = 128,
    DeviceJobs = 256,
    Notifications = 512
}

/// <summary>
/// The one idle poll of the database. Once a second, on a connection of its own, it asks one statement what could wait for
/// any of the workers below and signals only those: at rest the server runs this statement and little else, and work
/// nobody signalled is still found within a second. A signalled worker makes its own pass, in each owner's transaction, as
/// it always did; what this reports is a superset of what the pass finds and decides nothing.
/// While it runs, the workers wait for their signals, with a slow pass of their own (<see cref="FallbackInterval"/>) as a
/// safety net. When it cannot reach the database, or a worker runs without it, they poll at their own intervals.
/// </summary>
internal sealed class BackgroundWorkWatch : BackgroundService
{
    internal static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private readonly string _connectionString;
    private readonly DatabaseInitializationReadiness _readiness;
    private readonly ILogger<BackgroundWorkWatch> _logger;
    private readonly Route[] _routes;

    /// <param name="Work">Any of these waiting concerns the worker.</param>
    /// <param name="Repeat">Signalled on every look while it waits, not only when it appears or is gone.</param>
    /// <param name="Mark">A mark whose change concerns the worker.</param>
    private sealed record Route(CoalescingWakeSignal Signal, BackgroundWork Work, bool Repeat = true, Func<Observation, string?>? Mark = null);

    /// <summary>The marks change whenever a row of that configuration does; they say nothing about what it holds.</summary>
    internal sealed record Observation(BackgroundWork Waiting, string? Accounts, string? Channels, string? VoiceDevices);

    public BackgroundWorkWatch(
        IConfiguration configuration,
        DatabaseInitializationReadiness readiness,
        ILogger<BackgroundWorkWatch> logger,
        RunWorkerWakeSignal runs,
        ExecJobWakeSignal jobs,
        DeviceJobWakeSignal deviceJobs,
        UserNotificationWakeSignal notifications,
        EsphomeVoiceChangeSignal voiceDevices,
        ChannelRuntimeWakeSignal channelRuntime,
        ChannelInboxWakeSignal inbox,
        ChannelTransportWakeSignal outbox,
        ChannelVoiceOutboxWakeSignal voiceOutbox,
        ChannelTopologyWakeSignal topology,
        ChannelActivityWakeSignal activity,
        ChannelVoiceActivityWakeSignal voiceActivity,
        ChannelTypingWakeSignal typing)
    {
        _connectionString = ConfigurationValue.Required(configuration.GetConnectionString("Postgres"), "ConnectionStrings:Postgres");
        _readiness = readiness;
        _logger = logger;
        // A channel run in progress keeps the workers that show and answer it at their own pace, and its end is a signal too:
        // what the end leaves to do (a reply to speak, a failure to report, a reaction to clear) is found at once.
        _routes =
        [
            new(runs, BackgroundWork.QueuedRuns),
            new(jobs, BackgroundWork.QueuedJobs),
            new(deviceJobs, BackgroundWork.DeviceJobs, Repeat: false, Mark: seen => seen.Accounts),
            new(notifications, BackgroundWork.Notifications),
            new(voiceDevices, BackgroundWork.None, Mark: seen => seen.Accounts + seen.VoiceDevices),
            new(channelRuntime, BackgroundWork.None, Mark: seen => seen.Accounts + seen.Channels),
            new(inbox, BackgroundWork.ChannelInbox),
            new(outbox, BackgroundWork.ChannelOutbox | BackgroundWork.ChannelRuns),
            new(voiceOutbox, BackgroundWork.ChannelVoiceOutbox | BackgroundWork.ChannelRuns),
            new(topology, BackgroundWork.ChannelTopology),
            new(activity, BackgroundWork.ChannelRuns | BackgroundWork.ChannelOutbox | BackgroundWork.ReactionCleanup),
            new(voiceActivity, BackgroundWork.ChannelRuns | BackgroundWork.ChannelVoiceOutbox),
            new(typing, BackgroundWork.ChannelRuns, Repeat: false)
        ];
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _readiness.WaitAsync(stoppingToken);
            while (true)
            {
                try { await WatchAsync(stoppingToken); }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
                    if (_logger.IsEnabled(LogLevel.Warning))
                        _logger.LogWarning(exception, "The look for waiting background work failed; the workers poll by themselves until it is back.");
                }
                finally { SetWatched(false); }
                await Task.Delay(ReconnectDelay, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        await using var connection = await SystemDb.OpenAsync(_connectionString, cancellationToken);
        await using var command = await PrepareAsync(connection, cancellationToken);
        Observation? last = null;
        while (true)
        {
            var seen = await ReadAsync(command, cancellationToken);
            if (last is null) SetWatched(true);
            else Distribute(last, seen);
            last = seen;
            await Task.Delay(Interval, cancellationToken);
        }
    }

    // Every worker looks once when this starts or stops, so none sleeps on an interval chosen before.
    private void SetWatched(bool watched)
    {
        foreach (var route in _routes)
        {
            route.Signal.Watched = watched;
            route.Signal.Signal();
        }
    }

    internal void Distribute(Observation last, Observation seen)
    {
        foreach (var route in _routes)
        {
            var before = last.Waiting & route.Work;
            var now = seen.Waiting & route.Work;
            if (now != before || route.Repeat && now != BackgroundWork.None
                || route.Mark is { } mark && mark(seen) != mark(last))
                route.Signal.Signal();
        }
    }

    internal static async Task<NpgsqlCommand> PrepareAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        var command = new NpgsqlCommand("SELECT waiting, accounts, channels, voice_devices FROM harness_background_work()", connection) { CommandTimeout = 10 };
        await command.PrepareAsync(cancellationToken);
        return command;
    }

    internal static async Task<Observation> ReadAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new((BackgroundWork)reader.GetInt32(0), Text(1), Text(2), Text(3));

        string? Text(int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    }

    // Each question is one probe of the partial index that holds only waiting rows, so it costs the same with a million
    // finished ones. Only a failed channel turn leaves nothing that waits: one that began and ended between two looks was
    // never seen running, so those of the last minute without a report are asked for. PL/pgSQL keeps the plans for the connection. A mark is a digest of the row versions (xmin): it changes
    // with every committed write to those few configuration rows, whoever makes it.
    internal static readonly string FunctionSql = $"""
        CREATE OR REPLACE FUNCTION harness_background_work()
            RETURNS TABLE (waiting integer, accounts text, channels text, voice_devices text)
            LANGUAGE plpgsql STABLE SECURITY DEFINER AS
            $fn$
            BEGIN
                RETURN QUERY SELECT
                    {Bit(BackgroundWork.ChannelRuns, """
                        SELECT 1 FROM runs run WHERE run.status IN ('queued','running') AND run.channel_origin_event_id IS NOT NULL
                        """)}
                  + {Bit(BackgroundWork.ChannelInbox, """
                        SELECT 1 FROM channel_inbound_events event WHERE event.status IN ('received','processing')
                            AND (event.status='received' AND event.available_at <= clock_timestamp() OR event.lease_until < clock_timestamp())
                        """)}
                  + {Bit(BackgroundWork.ChannelOutbox, """
                        SELECT 1 FROM channel_outbox item WHERE item.status IN ('queued','sending')
                            AND (item.status='queued' AND item.available_at <= clock_timestamp() OR item.lease_until < clock_timestamp())
                        UNION ALL
                        SELECT 1 FROM runs run
                        JOIN channel_inbound_events event ON event.id=run.channel_origin_event_id
                            AND event.status='admitted' AND event.kind='message' AND event.channel_mode='text'
                        WHERE run.status='failed' AND run.channel_origin_event_id IS NOT NULL
                            AND COALESCE(run.completed_at, run.created_at) > clock_timestamp() - interval '1 minute'
                            AND NOT EXISTS (SELECT 1 FROM channel_outbox report WHERE report.source_run_id=run.id AND report.source_run_sequence IS NULL)
                        """)}
                  + {Bit(BackgroundWork.ChannelVoiceOutbox, """
                        SELECT 1 FROM channel_voice_outbox item WHERE item.status IN ('queued','playing')
                            AND (item.status='queued' OR item.lease_until < clock_timestamp())
                        """)}
                  + {Bit(BackgroundWork.ChannelTopology, """
                        SELECT 1 FROM channel_topology_events event WHERE event.status IN ('received','processing')
                            AND (event.status='received' AND event.available_at <= clock_timestamp() OR event.lease_until < clock_timestamp())
                        """)}
                  + {Bit(BackgroundWork.ReactionCleanup, """
                        SELECT 1 FROM channel_inbound_events event
                        JOIN channel_accounts connection ON connection.id=event.account_id AND connection.enabled
                        WHERE event.activity_reaction_cleanup_required
                        """)}
                  + {Bit(BackgroundWork.QueuedRuns, """
                        SELECT 1 FROM runs run WHERE run.status='queued'
                        UNION ALL
                        SELECT 1 FROM runs run WHERE run.provider_wait_since IS NOT NULL AND run.provider_wait_resume_at IS NOT NULL
                        """)}
                  + {Bit(BackgroundWork.QueuedJobs, "SELECT 1 FROM exec_jobs job WHERE job.status='queued'")}
                  + {Bit(BackgroundWork.DeviceJobs, "SELECT 1 FROM exec_jobs job WHERE job.device_id IS NOT NULL AND job.status='running'")}
                  + {Bit(BackgroundWork.Notifications, """
                        SELECT 1 FROM pending_user_questions question
                        JOIN users account ON account.id=question.owner_user_id AND account.state='active'
                        WHERE question.reminded_at IS NULL AND question.reminder_due_at <= clock_timestamp()
                        UNION ALL
                        SELECT 1 FROM user_notification_events event
                        JOIN users account ON account.id=event.owner_user_id AND account.state='active'
                        WHERE event.published_at IS NULL
                        UNION ALL
                        SELECT 1 FROM web_push_deliveries delivery
                        JOIN users account ON account.id=delivery.owner_user_id AND account.state='active'
                        WHERE delivery.delivered_at IS NULL AND delivery.abandoned_at IS NULL AND delivery.next_attempt_at <= clock_timestamp()
                        """)},
                    (SELECT md5(string_agg(account.id || account.state || account.role, ',' ORDER BY account.id)) FROM users account),
                    (SELECT md5(string_agg(connection.id || connection.xmin::text, ',' ORDER BY connection.id)) FROM channel_accounts connection)
                        || (SELECT md5(COALESCE(string_agg(binding.id || binding.xmin::text, ',' ORDER BY binding.id), '')) FROM channel_bindings binding),
                    (SELECT md5(string_agg(device.id || device.xmin::text, ',' ORDER BY device.id)) FROM esphome_voice_devices device);
            END
            $fn$;
        """;

    private static string Bit(BackgroundWork work, string sql) => $"CASE WHEN EXISTS ({sql}) THEN {(int)work} ELSE 0 END";
}
