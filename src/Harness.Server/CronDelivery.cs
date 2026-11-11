using Npgsql;

/// <summary>
/// Delivers a cron job's results to where the job was created (docs/execution.md#cron-and-isolated-occurrences): the web
/// conversation, as a Harness notice that starts no provider call, or the channel, as one message through the outbox.
/// Every ended run of a delivering job gets exactly one decision (cron_job_runs.delivery): delivered, nothing (there was
/// nothing to report) or unavailable (the origin cannot be reached), with one line saying where or why.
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

    internal enum Outcome { None, Decided, Deferred }

    /// <summary>Decides one ended run of this owner's delivering jobs. Deferred: every undecided run must wait (its web
    /// origin is mid-turn, or its channel took a scheduled message within the minimum interval), so the caller ends this owner's pass.</summary>
    internal async Task<Outcome> DeliverNextAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        Guid runId, jobId;
        string prompt, status;
        string? error, reply;
        Guid? originConversation, originEvent;
        bool asked, yielded, repeatedFailure, voice, reachable, originBusy, superseded;
        DateTime endedAt;
        await using (var command = new NpgsqlCommand($"""
            SELECT cr.run_id, j.id, j.prompt, r.status, r.error, origin.id, origin_event.id,
                (SELECT content FROM messages m WHERE m.run_id=r.id AND m.role='assistant' ORDER BY m.run_sequence DESC, m.id DESC LIMIT 1),
                EXISTS (SELECT 1 FROM tool_executions t WHERE t.run_id=r.id AND t.provider_tool_name='ask_user' AND t.status='succeeded'),
                EXISTS (SELECT 1 FROM tool_executions t WHERE t.run_id=r.id AND t.provider_tool_name='yield_until' AND t.status='succeeded'),
                COALESCE((SELECT previous_run.status='failed' FROM cron_job_runs previous
                    JOIN runs previous_run ON previous_run.id=previous.run_id
                    WHERE previous.cron_job_id=j.id AND (previous.created_at, previous.run_id) < (cr.created_at, cr.run_id)
                    ORDER BY previous.created_at DESC, previous.run_id DESC LIMIT 1), FALSE),
                j.origin_event_id IS NOT NULL AND COALESCE(origin_binding.channel_mode, origin_event.channel_mode, 'voice') = 'voice',
                j.origin_event_id IS NULL OR {ChannelReachableSql("origin_event", "origin_binding")},
                -- Must wait: a web origin mid-turn (or holding a team wait), or a channel that took a scheduled message
                -- within the minimum interval (Harness has no other rate limit on channel messages).
                CASE WHEN j.origin_event_id IS NULL
                    THEN EXISTS (SELECT 1 FROM runs busy WHERE busy.conversation_id=origin.id AND busy.owner_user_id=j.owner_user_id AND busy.status IN ('queued','running'))
                        OR EXISTS (SELECT 1 FROM team_waits waiting WHERE waiting.conversation_id=origin.id)
                    ELSE EXISTS (SELECT 1 FROM channel_outbox recent WHERE recent.source_cron_run_id IS NOT NULL
                        AND recent.owner_user_id=j.owner_user_id AND recent.binding_id=origin_event.binding_id
                        AND recent.created_at > clock_timestamp() - @minimum_interval) END,
                COALESCE(r.completed_at, clock_timestamp()),
                -- A newer result of the same job was posted: only the newest result is posted to a channel. A newer run that
                -- had nothing to report supersedes nothing, so the last real result is not lost behind it.
                EXISTS (SELECT 1 FROM cron_job_runs newer
                    WHERE newer.cron_job_id=j.id AND newer.delivery='delivered'
                      AND (newer.created_at, newer.run_id) > (cr.created_at, cr.run_id))
            FROM cron_jobs j
            JOIN cron_job_runs cr ON cr.cron_job_id=j.id
            JOIN runs r ON r.id=cr.run_id AND r.owner_user_id=j.owner_user_id
            LEFT JOIN conversations origin ON origin.id=j.origin_conversation_id AND origin.owner_user_id=j.owner_user_id
            LEFT JOIN channel_inbound_events origin_event ON origin_event.id=j.origin_event_id AND origin_event.owner_user_id=j.owner_user_id
            LEFT JOIN channel_bindings origin_binding ON origin_binding.id=origin_event.binding_id AND origin_binding.owner_user_id=j.owner_user_id
            WHERE j.owner_user_id=@owner AND j.deliver_to_origin AND cr.delivery IS NULL
              AND r.status IN ('succeeded','failed','cancelled')
            -- A run that must wait goes behind the others, so one long turn or one busy channel does not hold every job's results.
            -- A web origin takes its results in order; a channel's are decided newest first, so the newest is the one posted.
            ORDER BY 14, CASE WHEN j.origin_event_id IS NULL THEN cr.created_at END, cr.created_at DESC, cr.run_id DESC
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
        }

        var preview = Preview(prompt);
        // What there is to say, before where to say it: a run with nothing to report is settled whatever its origin's state.
        string? body = null;
        string? nothing = status switch
        {
            "cancelled" => "The run was cancelled.",
            "failed" when repeatedFailure => "The job failed again; its first failure was reported.",
            "succeeded" when asked => "The run asked a question; answer it in Run history.",
            "succeeded" when yielded => "The run paused itself; the reply of its continuation is delivered.",
            "succeeded" when string.IsNullOrWhiteSpace(reply) || reply.Trim() == NothingToReport => "The run had nothing to report.",
            _ => null
        };
        if (nothing is null)
            body = status == "failed"
                ? $"The scheduled run failed: {TextBounds.Truncate(string.IsNullOrWhiteSpace(error) ? "no error was recorded" : error.Trim(), MaximumErrorLength)}"
                : reply!.Trim();

        string decision, detail;
        Guid? changedConversation = null;
        var queuedChannelMessage = false;
        if (nothing is not null) (decision, detail) = ("nothing", nothing);
        else if (originConversation is null) (decision, detail) = ("unavailable", "The conversation that created this job no longer exists.");
        else if (voice) (decision, detail) = ("unavailable", "The job was created in a voice conversation; results are never spoken and stay in Run history.");
        else if (!reachable) (decision, detail) = ("unavailable", "The channel that created this job is disabled, removed or bound elsewhere.");
        else if (originEvent is not null && superseded)
            (decision, detail) = ("nothing", "A newer result of this job was posted instead; the channel takes one scheduled message every five minutes.");
        else if (originEvent is { } channelEvent)
        {
            if (originBusy) return Outcome.Deferred;
            var content = TextBounds.Truncate($"[Scheduled: {preview}]\n{body}", MaximumChannelLength);
            await using var insert = new NpgsqlCommand("""
                INSERT INTO channel_outbox (
                    id, owner_user_id, account_id, binding_id, source_cron_run_id, conversation_kind,
                    native_scope_id, native_conversation_id, native_thread_id, native_target_user_id, native_group_id, content)
                SELECT gen_random_uuid(), e.owner_user_id, e.account_id, e.binding_id, @run, e.conversation_kind,
                       e.native_scope_id, e.native_conversation_id, e.native_thread_id,
                       CASE WHEN e.conversation_kind='direct' THEN e.native_user_id END, e.native_group_id, @content
                FROM channel_inbound_events e WHERE e.id=@event AND e.owner_user_id=@owner
                ON CONFLICT DO NOTHING;
                """, connection, transaction);
            insert.Parameters.AddWithValue("run", runId);
            insert.Parameters.AddWithValue("event", channelEvent);
            insert.Parameters.AddWithValue("owner", ownerUserId);
            insert.Parameters.AddWithValue("content", content);
            await insert.ExecuteNonQueryAsync(cancellationToken);
            (decision, detail) = ("delivered", "Posted to the channel that created this job.");
            queuedChannelMessage = true;
        }
        else
        {
            // A web conversation mid-turn (or a team's root holding a wait a new run would end) takes the notice afterwards.
            if (originBusy) return Outcome.Deferred;
            var notice = $"{NoticeHeader}\nJob ID: {jobId:D}\nPrompt: {preview}\nRan: {YieldUntilTool.FormatUtc(endedAt)}\n\n{body}";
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
            (decision, detail) = ("delivered", "Shown in the conversation that created this job.");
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
        await transaction.CommitAsync(cancellationToken);
        if (changedConversation is { } changed) broadcaster?.NotifyDurableStateChanged(ownerUserId, changed);
        if (queuedChannelMessage)
        {
            channelWake?.Signal();
            channelActivity?.Signal();
        }
        return Outcome.Decided;
    }

    /// <summary>The request identity of the notice run a cron run's result is shown by: a wake-like turn nobody typed.</summary>
    internal static string NoticeRequestId(Guid cronRunId) => $"wake:cron-result:{cronRunId:N}";

    internal static string Preview(string prompt)
    {
        var compact = string.Join(' ', prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return compact.Length <= PromptPreviewLength ? compact : $"{TextBounds.Truncate(compact, PromptPreviewLength - 1)}…";
    }

    internal Task<IReadOnlyList<Guid>> OwnersAsync(CancellationToken cancellationToken) =>
        AccountDirectory.ActiveOwnersAsync(_connectionString, cancellationToken);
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
                foreach (var owner in await delivery.OwnersAsync(stoppingToken))
                    for (var count = 0; count < MaximumDecisionsPerOwner; count++)
                    {
                        CronDelivery.Outcome outcome;
                        try
                        {
                            outcome = await delivery.DeliverNextAsync(owner, stoppingToken);
                        }
                        catch (Exception failure) when (failure is NpgsqlException or InvalidOperationException && !stoppingToken.IsCancellationRequested)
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
