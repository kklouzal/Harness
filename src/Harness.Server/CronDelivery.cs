using Npgsql;

/// <summary>
/// Delivers a cron job's results (docs/execution.md#results-of-a-scheduled-job) to where the job was created, the web
/// conversation as a Harness notice that starts no provider call or the channel as one message through the outbox, or to
/// the text channel binding chosen for it in the Cron view, as one message through the outbox to that binding's route.
/// Every ended run of a delivering job gets exactly one decision (cron_job_runs.delivery): delivered, nothing (there was
/// nothing to report) or unavailable (the destination cannot be reached), with one line saying where or why.
/// It settles every beat of an agent's heartbeat the same way, also of one that keeps its reports in the history, and raises
/// the notifications a heartbeat's runs do not raise themselves: one for each report, none for a quiet or failed beat, and one
/// when failures switch the heartbeat off (<see cref="HeartbeatStore.PauseIfFailingAsync(string, Guid, Guid, CancellationToken)"/>).
/// </summary>
internal sealed class CronDelivery(
    IConfiguration configuration,
    AssistantDeltaBroadcaster? broadcaster = null,
    ChannelTransportWakeSignal? channelWake = null,
    ChannelActivityWakeSignal? channelActivity = null)
{
    /// <summary>A reply that is exactly this says the run has nothing to report this time; it is not delivered.</summary>
    internal const string NothingToReport = "NO_REPLY";
    /// <summary>Ends the prompt of each occurrence of a delivering job: the run itself learns where its reply goes and how
    /// to say nothing (the model that created the job is not the one that runs it).</summary>
    internal const string RunNote = "\n\n[Harness: your final reply to this scheduled run is posted to the conversation that " +
        "created the job. Reply exactly " + NothingToReport + " when there is nothing to report.]";
    /// <summary>The same for a job whose results go to a channel binding chosen in the Cron view (not where it was created).</summary>
    internal const string ChannelRunNote = "\n\n[Harness: your final reply to this scheduled run is posted to a chat channel. " +
        "Reply exactly " + NothingToReport + " when there is nothing to report.]";
    /// <summary>The least time between two scheduled messages to one channel binding. The outbox has no rate limit of its
    /// own, so a frequent schedule would flood the channel; results that end sooner wait, and only each job's newest goes.</summary>
    internal static readonly TimeSpan MinimumChannelInterval = TimeSpan.FromMinutes(5);
    internal const string NoticeHeader = "[Harness scheduled job result]";
    internal const int PromptPreviewLength = 80;
    private const int MaximumErrorLength = 300;
    // A channel message's content bound (channel_outbox.content) leaves room for the heading line.
    private const int MaximumChannelLength = 20_000;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    /// <summary>
    /// Whether a channel origin can take a delivery now: its binding still exists, is enabled, is a text binding, and its
    /// route still holds the address the job was created at (re-pointing the binding ends delivery; a reconnect does not).
    /// </summary>
    internal static string ChannelReachableSql(string originEvent, string binding) => $"""
        ({binding}.id IS NOT NULL AND {binding}.enabled AND {binding}.channel_mode = 'text' AND {originEvent}.channel_mode = 'text'
         AND EXISTS (SELECT 1 FROM channel_routes origin_route
             WHERE origin_route.binding_id = {binding}.id AND origin_route.enabled AND origin_route.account_id = {originEvent}.account_id
               AND origin_route.native_scope_id IS NOT DISTINCT FROM {originEvent}.native_scope_id
               AND origin_route.native_conversation_id = {originEvent}.native_conversation_id))
        """;

    /// <summary>
    /// Why a channel binding (alias <paramref name="binding"/>, its route <paramref name="route"/>) cannot take a job's
    /// result now, as one line, or NULL when it can: it must belong to the job's agent and be one enabled text channel
    /// (or one thread) of a server with an enabled route. A direct message is not one: a message there is addressed to the
    /// person who wrote the message it answers (channel_outbox.native_target_user_id), which a binding does not record. A
    /// forum is not one either: Cloak takes a forum message only inside a post, and Harness does not create posts. A
    /// binding has at most one route (channel_routes.binding_id is its key); the message goes to that route's address. The Cron view shows the same line, for the job's choice and for each
    /// binding it does not offer.
    /// </summary>
    internal static string BindingUnavailableSql(string binding, string route, string agent) => $"""
        CASE WHEN {binding}.agent_id <> {agent} THEN 'This channel binding now belongs to another agent.'
             WHEN {binding}.channel_mode <> 'text' THEN 'This is a voice channel; results are never spoken.'
             WHEN {binding}.conversation_kind <> 'group' THEN 'This is a direct message; results go only to a server channel or thread.'
             WHEN {binding}.routing_mode <> 'single' THEN 'This is a forum, where every message needs a post of its own; results go only to a text channel or thread.'
             WHEN NOT {binding}.enabled THEN 'This channel binding is disabled.'
             WHEN {route}.binding_id IS NULL OR NOT {route}.enabled THEN 'This channel binding has no enabled route.' END
        """;

    internal enum Outcome { None, Decided, Deferred }

    /// <summary>Decides one ended run of this owner's delivering jobs. Deferred: every undecided run must wait (its web
    /// origin is mid-turn or rewound, or its channel took a scheduled message within the minimum interval), so the caller ends this owner's pass.</summary>
    internal async Task<Outcome> DeliverNextAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        Guid runId, jobId;
        string prompt, status;
        string? error, reply;
        Guid? originConversation, originEvent, targetBinding;
        string? targetUnavailable, targetName;
        bool asked, yielded, repeatedFailure, voice, reachable, originBusy, superseded, timedOut, heartbeat, takesReports, delivers;
        int maxRunSeconds;
        DateTime endedAt;
        await using (var command = new NpgsqlCommand($"""
            SELECT cr.run_id, j.id, j.prompt, r.status, r.error, origin.id, origin_event.id,
                (SELECT content FROM messages m WHERE m.run_id=r.id AND m.role='assistant' ORDER BY m.run_sequence DESC, m.id DESC LIMIT 1),
                EXISTS (SELECT 1 FROM tool_executions t WHERE t.run_id=r.id AND t.provider_tool_name='ask_user' AND t.status='succeeded'),
                EXISTS (SELECT 1 FROM tool_executions t WHERE t.run_id=r.id AND t.provider_tool_name='yield_until' AND t.status='succeeded')
                    OR EXISTS (SELECT 1 FROM exec_jobs awaited WHERE awaited.conversation_id=r.conversation_id AND awaited.originating_run_id=r.id AND awaited.yielded),
                -- A timed-out run counts as a failure here: its result was lost the same way.
                COALESCE((SELECT previous_run.status='failed' OR previous.timed_out_at IS NOT NULL FROM cron_job_runs previous
                    JOIN runs previous_run ON previous_run.id=previous.run_id
                    WHERE previous.cron_job_id=j.id AND (previous.created_at, previous.run_id) < (cr.created_at, cr.run_id)
                    ORDER BY previous.created_at DESC, previous.run_id DESC LIMIT 1), FALSE),
                j.origin_event_id IS NOT NULL AND COALESCE(origin_binding.channel_mode, origin_event.channel_mode, 'voice') = 'voice',
                j.origin_event_id IS NULL OR {ChannelReachableSql("origin_event", "origin_binding")},
                -- Must wait: a web origin mid-turn (or holding a team wait, or with a pending rewind, which a notice run would
                -- put beyond redo and which would then hide the notice), or a channel (the chosen binding or the origin's) that
                -- took a scheduled message within the minimum interval (Harness has no other rate limit on channel messages).
                CASE WHEN j.delivery_binding_id IS NULL AND j.origin_event_id IS NULL
                    THEN EXISTS (SELECT 1 FROM runs busy WHERE busy.conversation_id=origin.id AND busy.owner_user_id=j.owner_user_id AND busy.status IN ('queued','running'))
                        OR EXISTS (SELECT 1 FROM team_waits waiting WHERE waiting.conversation_id=origin.id)
                        OR {CodingStore.PendingRewindSql("origin.id")}
                    ELSE EXISTS (SELECT 1 FROM channel_outbox recent WHERE recent.source_cron_run_id IS NOT NULL
                        AND recent.owner_user_id=j.owner_user_id AND recent.binding_id=COALESCE(j.delivery_binding_id, origin_event.binding_id)
                        AND recent.created_at > clock_timestamp() - @minimum_interval) END,
                COALESCE(r.completed_at, clock_timestamp()),
                -- A newer result of the same job was posted: only the newest result is posted to a channel. A newer run that
                -- had nothing to report supersedes nothing, so the last real result is not lost behind it.
                EXISTS (SELECT 1 FROM cron_job_runs newer
                    WHERE newer.cron_job_id=j.id AND newer.delivery='delivered'
                      AND (newer.created_at, newer.run_id) > (cr.created_at, cr.run_id)),
                j.delivery_binding_id, {BindingUnavailableSql("target", "target_route", "j.agent_id")}, target.display_name,
                cr.timed_out_at IS NOT NULL, j.max_run_duration_seconds,
                j.kind='heartbeat', {HeartbeatStore.TakesReportsSql("origin")}, {DeliversSql("j")}
            FROM cron_jobs j
            JOIN cron_job_runs cr ON cr.cron_job_id=j.id
            JOIN runs r ON r.id=cr.run_id AND r.owner_user_id=j.owner_user_id
            LEFT JOIN conversations origin ON origin.id=j.origin_conversation_id AND origin.owner_user_id=j.owner_user_id
            LEFT JOIN channel_inbound_events origin_event ON origin_event.id=j.origin_event_id AND origin_event.owner_user_id=j.owner_user_id
            LEFT JOIN channel_bindings origin_binding ON origin_binding.id=origin_event.binding_id AND origin_binding.owner_user_id=j.owner_user_id
            LEFT JOIN channel_bindings target ON target.id=j.delivery_binding_id AND target.owner_user_id=j.owner_user_id
            LEFT JOIN channel_routes target_route ON target_route.binding_id=target.id AND target_route.owner_user_id=j.owner_user_id
            WHERE j.owner_user_id=@owner AND ({DeliversSql("j")} OR j.kind='heartbeat') AND cr.delivery IS NULL
              AND r.status IN ('succeeded','failed','cancelled')
            -- A run that must wait goes behind the others, so one long turn or one busy channel does not hold every job's results.
            -- A web origin takes its results in order; a channel's are decided newest first, so the newest is the one posted.
            ORDER BY 14, CASE WHEN j.delivery_binding_id IS NULL AND j.origin_event_id IS NULL THEN cr.created_at END,
                cr.created_at DESC, cr.run_id DESC
            LIMIT 1 FOR UPDATE OF cr SKIP LOCKED;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("minimum_interval", MinimumChannelInterval);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return Outcome.None;
            runId = reader.GetGuid(0);
            jobId = reader.GetGuid(1);
            prompt = reader.GetString(2);
            status = reader.GetString(3);
            error = reader.IsDBNull(4) ? null : reader.GetString(4);
            originConversation = reader.IsDBNull(5) ? null : reader.GetGuid(5);
            originEvent = reader.IsDBNull(6) ? null : reader.GetGuid(6);
            reply = reader.IsDBNull(7) ? null : reader.GetString(7);
            asked = reader.GetBoolean(8);
            yielded = reader.GetBoolean(9);
            repeatedFailure = reader.GetBoolean(10);
            voice = reader.GetBoolean(11);
            reachable = reader.GetBoolean(12);
            originBusy = reader.GetBoolean(13);
            endedAt = reader.GetDateTime(14);
            superseded = reader.GetBoolean(15);
            targetBinding = reader.IsDBNull(16) ? null : reader.GetGuid(16);
            targetUnavailable = reader.IsDBNull(17) ? null : reader.GetString(17);
            targetName = reader.IsDBNull(18) ? null : reader.GetString(18);
            timedOut = reader.GetBoolean(19);
            maxRunSeconds = reader.GetInt32(20);
            heartbeat = reader.GetBoolean(21);
            takesReports = reader.GetBoolean(22);
            delivers = reader.GetBoolean(23);
        }

        var preview = Preview(prompt);
        var heading = heartbeat ? "[Heartbeat]" : $"[Scheduled: {preview}]";
        var failedBeat = heartbeat && (status == "failed" || status == "cancelled" && timedOut);
        // What there is to say, before where to say it: a run with nothing to report is settled whatever its origin's state.
        string? body = null;
        string? nothing = status switch
        {
            // One failure of a heartbeat is not news; a series switches it off with one notification.
            _ when failedBeat => $"The beat failed. {AgentHeartbeat.FailuresBeforePause} failures in a row switch the heartbeat off.",
            // The scheduler's own cancellation at the job's maximum duration is a lost result, reported once like a failure.
            "cancelled" when timedOut && repeatedFailure => "The run ran out of time after a failure or timeout; the first of that series was reported.",
            "cancelled" when !timedOut => "The run was cancelled.",
            "failed" when repeatedFailure => "The job failed again; its first failure was reported.",
            "succeeded" when asked => "The run asked a question; answer it in Run history.",
            "succeeded" when yielded => "The run paused itself; the reply of its continuation is delivered.",
            "succeeded" when string.IsNullOrWhiteSpace(reply) || reply.Trim() == NothingToReport => "The run had nothing to report.",
            _ => null
        };
        if (nothing is null)
            body = status switch
            {
                "failed" => $"The scheduled run failed: {TextBounds.Truncate(string.IsNullOrWhiteSpace(error) ? "no error was recorded" : error.Trim(), MaximumErrorLength)}",
                "cancelled" => $"The scheduled run reached its {ScheduledRunTimeLimit.Minutes(maxRunSeconds)} limit before it finished, " +
                    "so it has no result this time.",
                _ => reply!.Trim()
            };

        string decision, detail;
        Guid? changedConversation = null;
        var queuedChannelMessage = false;
        if (nothing is not null) (decision, detail) = ("nothing", nothing);
        else if (targetBinding is { } chosen)
        {
            if (targetUnavailable is not null) (decision, detail) = ("unavailable", targetUnavailable);
            else if (superseded) (decision, detail) = ("nothing", SupersededDetail);
            else if (originBusy) return Outcome.Deferred;
            else if (await QueueChannelMessageAsync(connection, transaction, """
                INSERT INTO channel_outbox (
                    id, owner_user_id, account_id, binding_id, source_cron_run_id, conversation_kind,
                    native_scope_id, native_conversation_id, native_thread_id, content)
                SELECT gen_random_uuid(), route.owner_user_id, route.account_id, route.binding_id, @run, b.conversation_kind,
                       route.native_scope_id, route.native_conversation_id, route.native_thread_id, @content
                FROM channel_routes route
                JOIN channel_bindings b ON b.id=route.binding_id AND b.owner_user_id=route.owner_user_id
                WHERE route.binding_id=@target AND route.owner_user_id=@owner AND route.enabled;
                """, runId, chosen, ownerUserId, heading, body!, cancellationToken))
            {
                (decision, detail) = ("delivered", $"Posted to the channel “{targetName}”.");
                queuedChannelMessage = true;
            }
            // The route went away since it was read: nothing guesses another address.
            else (decision, detail) = ("unavailable", "This channel binding has no enabled route.");
        }
        else if (heartbeat && !delivers) (decision, detail) = ("delivered", "Kept in Run history.");
        else if (originConversation is null) (decision, detail) = ("unavailable", heartbeat
            ? "The conversation chosen for reports no longer exists." : "The conversation that created this job no longer exists.");
        else if (heartbeat && !takesReports) (decision, detail) = ("unavailable", "The conversation chosen for reports now belongs to a channel.");
        else if (voice) (decision, detail) = ("unavailable", "The job was created in a voice conversation; results are never spoken and stay in Run history.");
        else if (!reachable) (decision, detail) = ("unavailable", "The channel that created this job is disabled, removed or bound elsewhere.");
        else if (originEvent is not null && superseded) (decision, detail) = ("nothing", SupersededDetail);
        else if (originEvent is { } channelEvent)
        {
            if (originBusy) return Outcome.Deferred;
            await QueueChannelMessageAsync(connection, transaction, """
                INSERT INTO channel_outbox (
                    id, owner_user_id, account_id, binding_id, source_cron_run_id, conversation_kind,
                    native_scope_id, native_conversation_id, native_thread_id, native_target_user_id, native_group_id, content)
                SELECT gen_random_uuid(), e.owner_user_id, e.account_id, e.binding_id, @run, e.conversation_kind,
                       e.native_scope_id, e.native_conversation_id, e.native_thread_id,
                       CASE WHEN e.conversation_kind='direct' THEN e.native_user_id END, e.native_group_id, @content
                FROM channel_inbound_events e WHERE e.id=@target AND e.owner_user_id=@owner
                ON CONFLICT DO NOTHING;
                """, runId, channelEvent, ownerUserId, heading, body!, cancellationToken);
            (decision, detail) = ("delivered", "Posted to the channel that created this job.");
            queuedChannelMessage = true;
        }
        else
        {
            // A web conversation mid-turn (or a team's root holding a wait a new run would end, or one rewound and not yet
            // continued) takes the notice afterwards.
            if (originBusy) return Outcome.Deferred;
            var notice = (heartbeat ? AgentHeartbeat.NoticeHeader : $"{NoticeHeader}\nJob ID: {jobId:D}\nPrompt: {preview}")
                + $"\nRan: {YieldUntilTool.FormatUtc(endedAt)}\n\n{body}";
            // A finished run that holds only the notice: the conversation shows it at once and its next turn reads it as
            // history, with no provider call now (the job's reply is already the answer; a model turn would only restate
            // it, per occurrence). Queued, then succeeded, so the usual turn-completed notification is raised.
            await using var insert = new NpgsqlCommand("""
                INSERT INTO runs (id, owner_user_id, conversation_id, request_id, status, execution_scope_id)
                SELECT @notice_run, @owner, @conversation, @request, 'queued',
                    (SELECT id FROM execution_scopes WHERE conversation_id=@conversation AND kind='ordinary')
                WHERE NOT EXISTS (SELECT 1 FROM runs WHERE conversation_id=@conversation AND owner_user_id=@owner AND request_id=@request);
                INSERT INTO messages (id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
                SELECT gen_random_uuid(), @owner, @conversation, @notice_run, 0, 'user', @content
                WHERE EXISTS (SELECT 1 FROM runs WHERE id=@notice_run);
                UPDATE runs SET status='succeeded', started_at=clock_timestamp(), completed_at=clock_timestamp()
                WHERE id=@notice_run AND owner_user_id=@owner;
                """, connection, transaction);
            insert.Parameters.AddWithValue("notice_run", Guid.NewGuid());
            insert.Parameters.AddWithValue("owner", ownerUserId);
            insert.Parameters.AddWithValue("conversation", originConversation.Value);
            insert.Parameters.AddWithValue("request", NoticeRequestId(runId));
            insert.Parameters.AddWithValue("content", TextBounds.Truncate(notice, ConversationWakeStore.MaximumMessageBytes / 4));
            await insert.ExecuteNonQueryAsync(cancellationToken);
            (decision, detail) = ("delivered", heartbeat ? "Shown in the chosen conversation." : "Shown in the conversation that created this job.");
            changedConversation = originConversation;
        }

        await using (var decide = new NpgsqlCommand(
            "UPDATE cron_job_runs SET delivery=@delivery, delivery_detail=@detail, delivered_at=clock_timestamp() WHERE run_id=@run AND delivery IS NULL",
            connection, transaction))
        {
            decide.Parameters.AddWithValue("delivery", decision);
            decide.Parameters.AddWithValue("detail", detail);
            decide.Parameters.AddWithValue("run", runId);
            await decide.ExecuteNonQueryAsync(cancellationToken);
        }
        // A heartbeat's report is the only thing it notifies of (the runs' trigger skips its turns). In a web conversation the
        // notice's own turn does that.
        if (heartbeat && nothing is null && changedConversation is null)
        {
            await using var notify = new NpgsqlCommand("""
                INSERT INTO user_notification_events (owner_user_id, conversation_id, run_id, kind)
                SELECT owner_user_id, conversation_id, id, 'turn_completed' FROM runs WHERE id=@run
                ON CONFLICT (run_id, kind) WHERE run_id IS NOT NULL DO NOTHING;
                """, connection, transaction);
            notify.Parameters.AddWithValue("run", runId);
            await notify.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        // Apart from the decision, whose transaction holds the run: the schedule lock comes before it. Should this not happen, the
        // scheduler does it before the next beat.
        if (failedBeat) await HeartbeatStore.PauseIfFailingAsync(_connectionString, ownerUserId, jobId, cancellationToken);
        if (changedConversation is { } changed) broadcaster?.NotifyDurableStateChanged(ownerUserId, changed);
        if (queuedChannelMessage)
        {
            channelWake?.Signal();
            channelActivity?.Signal();
        }
        return Outcome.Decided;
    }

    private const string SupersededDetail =
        "A newer result of this job was posted instead; the channel takes one scheduled message every five minutes.";

    /// <summary>Whether a job (alias <paramref name="job"/>) delivers its results anywhere: to its origin or to a chosen binding.</summary>
    internal static string DeliversSql(string job) => $"({job}.deliver_to_origin OR {job}.delivery_binding_id IS NOT NULL)";

    // One scheduled channel message, its heading ("[Scheduled: <prompt preview>]") then the result, written by the given INSERT (its
    // @target names the address source); whether a row was written.
    private static async Task<bool> QueueChannelMessageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql,
        Guid runId, Guid target, Guid ownerUserId, string heading, string body, CancellationToken cancellationToken)
    {
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("run", runId);
        insert.Parameters.AddWithValue("target", target);
        insert.Parameters.AddWithValue("owner", ownerUserId);
        insert.Parameters.AddWithValue("content", TextBounds.Truncate($"{heading}\n{body}", MaximumChannelLength));
        return await insert.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    /// <summary>The request identity of the notice run a cron run's result is shown by: a wake-like turn nobody typed.</summary>
    internal static string NoticeRequestId(Guid cronRunId) => $"{NoticeRequestPrefix}{cronRunId:N}";
    internal const string NoticeRequestPrefix = "wake:cron-result:";

    internal static string Preview(string prompt)
    {
        var compact = string.Join(' ', prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= PromptPreviewLength ? compact : $"{TextBounds.Truncate(compact, PromptPreviewLength - 1)}…";
    }

    internal Task<IReadOnlyList<Guid>> OwnersAsync(CancellationToken cancellationToken) =>
        AccountDirectory.OwnersWithUndecidedCronRunsAsync(_connectionString, cancellationToken);
}

/// <summary>Runs <see cref="CronDelivery"/> after cron runs end (the cron wake signal) and at a short fallback interval,
/// which also retries a web origin that was busy.</summary>
internal sealed class CronDeliveryWorker(
    CronDelivery delivery,
    CronJobWakeSignal wakeSignal,
    DatabaseInitializationReadiness readiness,
    ILogger<CronDeliveryWorker> logger) : BackgroundService
{
    internal static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(15);
    private const int MaximumDecisionsPerOwner = 64;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var decided = false;
                IReadOnlyList<Guid> owners = [];
                try
                {
                    owners = await delivery.OwnersAsync(stoppingToken);
                }
                catch (Exception failure) when (DatabaseFailure.IsTransient(failure))
                {
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(failure, "Scheduled-job delivery storage is unavailable; it is retried");
                }
                foreach (var owner in owners)
                    for (var count = 0; count < MaximumDecisionsPerOwner; count++)
                    {
                        CronDelivery.Outcome outcome;
                        try
                        {
                            outcome = await delivery.DeliverNextAsync(owner, stoppingToken);
                        }
                        catch (Exception failure) when (failure is NpgsqlException or TimeoutException or InvalidOperationException && !stoppingToken.IsCancellationRequested)
                        {
                            // One owner's failed delivery (a constraint, a lost connection) is retried next pass; the others go on.
                            if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(failure, "Scheduled-job delivery failed for one owner; it is retried");
                            break;
                        }
                        if (outcome != CronDelivery.Outcome.Decided) break;
                        decided = true;
                    }
                // A decision can free a one-shot for retirement.
                if (decided) wakeSignal.Signal();
                await wakeSignal.WaitDeliveryAsync(FallbackInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal hosted-service shutdown.
        }
    }
}
