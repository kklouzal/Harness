using Npgsql;
using NpgsqlTypes;

/// <summary>What an agent's heartbeat has beside an interval job's fields: when it may run, until when a due beat waits for
/// its provider, why Harness switched it off (null: the user did, or it is on), and the web conversation that takes its reports.</summary>
internal sealed record CronHeartbeat(ActiveHours? Hours, DateTime? HeldUntil, string? PauseReason, Guid? ConversationId);

/// <summary>The definition the user saves. Without a <c>Provider</c> the stored provider, model and thinking level stay. At most one
/// of <c>ConversationId</c> and <c>BindingId</c>; neither keeps reports in Run history.</summary>
internal sealed record HeartbeatInput(bool Enabled, string Prompt, int IntervalSeconds, ActiveHours? Hours, ProviderConfig? Provider,
    string Model, string? ReasoningEffort, Guid? ConversationId = null, Guid? BindingId = null);

/// <summary>The newest report of the beats before, and when that beat ended.</summary>
internal sealed record HeartbeatReport(string Content, DateTime EndedAt);

/// <summary>
/// An agent's heartbeat (docs/execution.md#agent-heartbeat): the agent looks at what the user's heartbeat prompt names, at the
/// user's interval, and stays quiet unless it has something to report. It is the agent's one cron job of kind 'heartbeat',
/// scheduled, run, stopped and delivered as cron jobs are; every beat starts with a fresh context.
/// </summary>
internal static class AgentHeartbeat
{
    internal const int MinimumIntervalSeconds = 5 * 60;
    internal const int MaximumIntervalSeconds = 7 * CronSchedule.SecondsPerDay;
    internal const int MaximumRunSeconds = 10 * 60;
    /// <summary>This many failed beats in a row switch the heartbeat off, with one notification.</summary>
    internal const int FailuresBeforePause = 5;
    internal const int MaximumReportLength = 4_000;
    internal const int RunRetentionDays = 30;
    internal const string ConversationTitle = "Heartbeat";
    /// <summary>Opens the notice a web conversation gets for a report; the page names the notice after it.</summary>
    internal const string NoticeHeader = "[Harness heartbeat report]";

    /// <summary>Whether a conversation is a heartbeat's own. Its beats are not read by Dreaming, skill learning or the semantic
    /// memory index: each would spend model calls on a check that mostly found nothing.</summary>
    internal static string ConversationSql(string conversation) =>
        $"EXISTS (SELECT 1 FROM cron_jobs heartbeat WHERE heartbeat.conversation_id={conversation} AND heartbeat.kind='heartbeat')";

    // The same in every beat of every heartbeat, and before the only part that changes, so a provider's prompt cache holds
    // everything up to the last report.
    internal const string RunNote = "\n\n[Harness: this is your heartbeat, a check that runs by itself. Nobody wrote this message and " +
        "nobody is waiting. Look at what the text above asks for. When there is nothing new to report, reply with exactly " +
        CronDelivery.NothingToReport + " and no other text: nobody sees that reply. Otherwise your final reply is the report the user reads.]";

    /// <summary>What one beat is asked: the user's text, the constant note, and last the newest report for comparison.</summary>
    internal static string RunPrompt(string prompt, HeartbeatReport? last) => prompt + RunNote + (last is null ? ""
        : $"\n\n[Harness: you last reported at {YieldUntilTool.FormatUtc(last.EndedAt)}. The user has read that report, so do not repeat it. " +
            $"If nothing changed since, there is nothing new to report. It said:]\n{last.Content}");
}

/// <summary>Reads and changes heartbeats. Everything that changes one holds the owner's schedule lock, as the scheduler does.</summary>
internal sealed class HeartbeatStore(IConfiguration configuration, CronJobStore jobs, TimeZoneInfo? zone = null)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly TimeZoneInfo _zone = zone ?? InstanceTimeZone.Current.Zone;

    internal const int MaximumConversationChoices = 100;
    internal sealed record ConversationChoice(Guid Id, string Title);
    internal sealed record View(CronJobRecord? Job, string? LastReply, IReadOnlyList<ConversationChoice> Conversations);

    /// <summary>The agent's heartbeat (none before it is first saved), its last run's final reply, and the conversations that can
    /// take its reports, the most recently active first. Null when the agent is not the owner's.</summary>
    internal async Task<View?> ReadAsync(Guid owner, Guid agent, CancellationToken cancellationToken)
    {
        var conversations = new List<ConversationChoice>();
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken))
        {
            await using var command = new NpgsqlCommand($"""
                SELECT EXISTS (SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner);
                SELECT c.id, c.title FROM conversations c
                WHERE c.owner_user_id=@owner AND c.agent_id=@agent AND {TakesReportsSql("c")}
                ORDER BY {ConversationDirectory.LastActivitySql} DESC NULLS LAST, c.created_at DESC, c.id LIMIT @limit;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("limit", MaximumConversationChoices);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (!reader.GetBoolean(0)) return null;
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) conversations.Add(new(reader.GetGuid(0), reader.GetString(1)));
        }
        var job = await jobs.GetHeartbeatAsync(owner, agent, cancellationToken);
        var reply = job?.LastRun is { } last
            ? (await jobs.ReadRepliesAsync(owner, [last.Id], AgentHeartbeat.MaximumReportLength, cancellationToken)).GetValueOrDefault(last.Id)
            : null;
        return new(job, reply, conversations);
    }

    /// <summary>
    /// Whether conversation <paramref name="conversation"/> can take reports: one of the agent's own that people read on the web.
    /// Not a scheduled job's or a subagent's, and not a channel's: a report can hold what only the owner may see, and a channel's
    /// conversation answers other people. A channel takes reports through its binding.
    /// </summary>
    internal static string TakesReportsSql(string conversation) => $"""
        (NOT EXISTS (SELECT 1 FROM cron_jobs own WHERE own.conversation_id={conversation}.id)
         AND NOT EXISTS (SELECT 1 FROM team_members member WHERE member.conversation_id={conversation}.id)
         AND NOT EXISTS (SELECT 1 FROM channel_bindings bound WHERE bound.conversation_id={conversation}.id)
         AND NOT EXISTS (SELECT 1 FROM channel_binding_subconversations bound WHERE bound.conversation_id={conversation}.id))
        """;

    /// <summary>
    /// Creates the agent's heartbeat (<paramref name="expectedRevision"/> null) or changes it. Only this job and its own
    /// conversation change: the agent, its conversations and their provider threads stay as they are. A beat in progress goes on.
    /// Switching it on, or another interval or other active hours, starts a new interval now; a series of failures starts anew.
    /// </summary>
    internal async Task<CronMutationResult> SaveAsync(Guid owner, Guid agent, HeartbeatInput input, long? expectedRevision, DateTime utcNow,
        CancellationToken cancellationToken)
    {
        await using (var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken))
        {
            await CronJobStore.LockScheduleAsync(ownerDb.Connection, ownerDb.Transaction, owner, cancellationToken);
            (Guid Id, Guid Conversation, int Interval, DateTime NextRunAt, long Revision, bool Off, ActiveHours? Hours, Guid? TargetConversation, Guid? Binding)? stored = null;
            await using (var command = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner);
                SELECT id, conversation_id, interval_seconds, next_run_at, revision, paused_at IS NOT NULL, active_from, active_until, active_days,
                       CASE WHEN deliver_to_origin THEN origin_conversation_id END, delivery_binding_id
                FROM cron_jobs WHERE agent_id=@agent AND owner_user_id=@owner AND kind='heartbeat' FOR UPDATE;
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                command.Parameters.AddWithValue("agent", agent);
                command.Parameters.AddWithValue("owner", owner);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                if (!reader.GetBoolean(0)) return new(CronMutationStatus.NotFound);
                await reader.NextResultAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                    stored = (reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2), reader.GetDateTime(3), reader.GetInt64(4), reader.GetBoolean(5),
                        CronJobStore.ReadHours(reader, 6), reader.IsDBNull(9) ? null : reader.GetGuid(9), reader.IsDBNull(10) ? null : reader.GetGuid(10));
            }
            if (stored?.Revision != expectedRevision
                || (input.Provider is { } provider ? !await CronJobStore.LockProviderSnapshotAsync(ownerDb.Connection, ownerDb.Transaction, owner, provider, cancellationToken)
                    : stored is null))
                return new(CronMutationStatus.Conflict);
            // A destination that is kept is not checked again: other changes save while it is unreachable, and each report says why.
            if (input.BindingId is { } binding && binding != stored?.Binding && await CronJobStore.DeliveryBindingErrorAsync(
                    ownerDb.Connection, ownerDb.Transaction, owner, agent, binding, cancellationToken) is { } refused)
                return refused;
            if (input.ConversationId is { } target && target != stored?.TargetConversation && !await TakesReportsAsync(ownerDb, agent, target, cancellationToken))
                return new(CronMutationStatus.Invalid, Error: "Reports go to one of this agent's own web conversations. Choose another one.", Code: "conversation_unavailable");

            // While a beat is due and waits, saving another prompt or model does not lose it.
            var continues = input.Enabled && stored is { Off: false } known && known.Interval == input.IntervalSeconds && known.Hours == input.Hours;
            var nextRunAt = continues ? stored!.Value.NextRunAt : CronSchedule.NextBeat(utcNow, utcNow, input.IntervalSeconds, input.Hours, _zone);
            await using var save = new NpgsqlCommand("""
                INSERT INTO conversations (id, owner_user_id, agent_id, title, provider_id, selected_model, reasoning_effort)
                SELECT @conversation, @owner, @agent, @title, @provider, @model, @effort WHERE @create;
                UPDATE conversations SET provider_id=@provider, selected_model=@model, reasoning_effort=@effort
                WHERE id=@conversation AND owner_user_id=@owner AND NOT @create AND @provider::uuid IS NOT NULL;

                INSERT INTO cron_jobs (id, owner_user_id, agent_id, conversation_id, kind, prompt, interval_seconds, max_run_duration_seconds, isolated, next_run_at)
                SELECT @id, @owner, @agent, @conversation, 'heartbeat', @prompt, @interval, @duration, TRUE, @next WHERE @create;
                -- A report goes only where its beat was to report, and under that place's rules for memory: the undecided ones stay in the history.
                UPDATE cron_job_runs cr SET delivery='nothing', delivered_at=clock_timestamp(),
                    delivery_detail='Where reports go changed while this beat ran.'
                FROM cron_jobs j
                WHERE j.id=@id AND cr.cron_job_id=j.id AND cr.delivery IS NULL AND (@target::uuid IS NOT NULL OR @binding::uuid IS NOT NULL)
                  AND (j.delivery_binding_id IS DISTINCT FROM @binding OR CASE WHEN j.deliver_to_origin THEN j.origin_conversation_id END IS DISTINCT FROM @target);
                UPDATE cron_jobs SET prompt=@prompt, interval_seconds=@interval, max_run_duration_seconds=@duration,
                    active_from=@from, active_until=@until, active_days=@days, next_run_at=@next,
                    pending_due_at=CASE WHEN @continues THEN pending_due_at END, held_until=NULL,
                    paused_at=CASE WHEN NOT @enabled THEN COALESCE(paused_at, clock_timestamp()) END, pause_reason=NULL,
                    origin_conversation_id=@target, deliver_to_origin=@target::uuid IS NOT NULL, delivery_binding_id=@binding,
                    revision=revision + CASE WHEN @create THEN 0 ELSE 1 END, updated_at=clock_timestamp()
                WHERE id=@id AND owner_user_id=@owner;
                """, ownerDb.Connection, ownerDb.Transaction);
            save.Parameters.AddWithValue("create", stored is null);
            save.Parameters.AddWithValue("id", stored?.Id ?? Guid.NewGuid());
            save.Parameters.AddWithValue("conversation", stored?.Conversation ?? Guid.NewGuid());
            save.Parameters.AddWithValue("owner", owner);
            save.Parameters.AddWithValue("agent", agent);
            save.Parameters.AddWithValue("title", AgentHeartbeat.ConversationTitle);
            save.Parameters.Add("provider", NpgsqlDbType.Uuid).Value = (object?)input.Provider?.Id ?? DBNull.Value;
            save.Parameters.AddWithValue("model", input.Model);
            save.Parameters.Add("effort", NpgsqlDbType.Text).Value = (object?)input.ReasoningEffort ?? DBNull.Value;
            save.Parameters.AddWithValue("prompt", input.Prompt);
            save.Parameters.AddWithValue("interval", input.IntervalSeconds);
            save.Parameters.AddWithValue("duration", AgentHeartbeat.MaximumRunSeconds);
            save.Parameters.AddWithValue("next", NpgsqlDbType.TimestampTz, nextRunAt);
            save.Parameters.Add("from", NpgsqlDbType.Time).Value = input.Hours?.From is { } from ? from.ToTimeSpan() : DBNull.Value;
            save.Parameters.Add("until", NpgsqlDbType.Time).Value = input.Hours?.Until is { } until ? until.ToTimeSpan() : DBNull.Value;
            save.Parameters.Add("days", NpgsqlDbType.Smallint).Value = input.Hours?.Days is { } days ? (short)days : DBNull.Value;
            save.Parameters.AddWithValue("continues", continues);
            save.Parameters.AddWithValue("enabled", input.Enabled);
            save.Parameters.Add("target", NpgsqlDbType.Uuid).Value = (object?)input.ConversationId ?? DBNull.Value;
            save.Parameters.Add("binding", NpgsqlDbType.Uuid).Value = (object?)input.BindingId ?? DBNull.Value;
            await save.ExecuteNonQueryAsync(cancellationToken);
            await ownerDb.CommitAsync(cancellationToken);
        }
        var saved = await jobs.GetHeartbeatAsync(owner, agent, cancellationToken);
        return saved is null ? new(CronMutationStatus.NotFound) : new(CronMutationStatus.Succeeded, saved);
    }

    private static async Task<bool> TakesReportsAsync(OwnerTransaction ownerDb, Guid agent, Guid conversation, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT 1 FROM conversations c WHERE c.id=@conversation AND c.owner_user_id=@owner AND c.agent_id=@agent AND {TakesReportsSql("c")}
            FOR KEY SHARE OF c;
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", ownerDb.OwnerUserId);
        command.Parameters.AddWithValue("agent", agent);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>
    /// Queues one beat now, on or off and at any hour: the user asked for it, so it takes the ordinary run queue without asking
    /// for room first. It stands in for a beat that is waiting; the interval goes on. Active while a run of the heartbeat is
    /// queued or running, Unavailable while its provider cannot serve it.
    /// </summary>
    internal async Task<(CronMutationStatus Status, Guid Conversation)> RunNowAsync(Guid owner, Guid agent, DateTime utcNow, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, owner, cancellationToken);
        await CronJobStore.LockScheduleAsync(ownerDb.Connection, ownerDb.Transaction, owner, cancellationToken);
        if (!await AccountDirectory.HoldActiveAsync(ownerDb.Connection, ownerDb.Transaction, owner, cancellationToken))
            return (CronMutationStatus.NotFound, default);
        Guid job, conversation;
        string prompt;
        DateTime nextRunAt;
        await using (var command = new NpgsqlCommand($"""
            SELECT j.id, j.conversation_id, j.prompt, j.next_run_at,
                EXISTS (SELECT 1 FROM runs r WHERE r.conversation_id=j.conversation_id AND r.owner_user_id=j.owner_user_id AND r.status IN ('queued','running')),
                p.enabled AND {ProviderUsage.ServesConversationsSql("p")}
            FROM cron_jobs j
            JOIN conversations c ON c.id=j.conversation_id AND c.owner_user_id=j.owner_user_id
            JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE j.agent_id=@agent AND j.owner_user_id=@owner AND j.kind='heartbeat'
            FOR UPDATE OF j;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            command.Parameters.AddWithValue("agent", agent);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return (CronMutationStatus.NotFound, default);
            if (reader.GetBoolean(4)) return (CronMutationStatus.Active, default);
            if (!reader.GetBoolean(5)) return (CronMutationStatus.Unavailable, default);
            (job, conversation, prompt, nextRunAt) = (reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetDateTime(3));
        }
        await CronJobStore.AdmitAsync(ownerDb, new(job, agent, conversation, AgentHeartbeat.RunPrompt(prompt, await LastReportAsync(ownerDb, job, cancellationToken)),
            Isolated: true, OneShot: false, utcNow, nextRunAt), cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
        return (CronMutationStatus.Succeeded, conversation);
    }

    // The heartbeat's newest report since it was last saved, for the next beat to compare with: the only thing one beat learns
    // from the ones before. A save starts it anew, since the report may be about another prompt or was not meant for the place
    // reports go to now.
    internal static async Task<HeartbeatReport?> LastReportAsync(OwnerTransaction ownerDb, Guid job, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT left(btrim(reply.content, E' \t\r\n'), @maximum + 1), run.completed_at
            FROM cron_jobs j
            JOIN cron_job_runs cr ON cr.cron_job_id=j.id
            JOIN runs run ON run.id=cr.run_id AND run.owner_user_id=cr.owner_user_id
            CROSS JOIN LATERAL {FinalReplySql("run")} reply
            WHERE j.id=@job AND j.owner_user_id=@owner AND cr.created_at >= j.updated_at AND {ReportedSql("cr", "run", "reply")}
            ORDER BY cr.created_at DESC, cr.run_id DESC LIMIT 1;
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("job", job);
        command.Parameters.AddWithValue("owner", ownerDb.OwnerUserId);
        command.Parameters.AddWithValue("maximum", AgentHeartbeat.MaximumReportLength);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var content = reader.GetString(0);
        return new(content.Length <= AgentHeartbeat.MaximumReportLength ? content
            : TextBounds.Truncate(content, AgentHeartbeat.MaximumReportLength - 1) + "…", reader.GetDateTime(1));
    }

    private static string FinalReplySql(string run) =>
        $"(SELECT content FROM messages WHERE run_id={run}.id AND role='assistant' ORDER BY run_sequence DESC, id DESC LIMIT 1)";

    // A beat with something to say. A beat CronDelivery decided to have nothing to report is passed over without its reply being read.
    private static string ReportedSql(string beat, string run, string reply) => $"""
        ({beat}.delivery IS DISTINCT FROM 'nothing' AND {run}.status='succeeded'
         AND btrim({reply}.content, E' \t\r\n') NOT IN ('', '{CronDelivery.NothingToReport}'))
        """;

    /// <summary>No run of the owner waits for this provider. A queued one goes first: runs start in the order they were queued.</summary>
    internal static async Task<bool> QueueIsFreeAsync(OwnerTransaction ownerDb, Guid provider, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT NOT EXISTS (SELECT 1 FROM runs WHERE owner_user_id=@owner AND provider_id=@provider AND status='queued')", ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("owner", ownerDb.OwnerUserId);
        command.Parameters.AddWithValue("provider", provider);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    internal static async Task PostponeAsync(OwnerTransaction ownerDb, Guid job, DateTime? pending, DateTime nextRunAt, DateTime? heldUntil,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "UPDATE cron_jobs SET pending_due_at=@pending, next_run_at=@next, held_until=@held WHERE id=@job", ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("job", job);
        command.Parameters.Add("pending", NpgsqlDbType.TimestampTz).Value = (object?)pending ?? DBNull.Value;
        command.Parameters.AddWithValue("next", NpgsqlDbType.TimestampTz, nextRunAt);
        command.Parameters.Add("held", NpgsqlDbType.TimestampTz).Value = (object?)heldUntil ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Switches a heartbeat off after a failed beat when that was the last of <see cref="AgentHeartbeat.FailuresBeforePause"/> in a row.</summary>
    internal static async Task PauseIfFailingAsync(string connectionString, Guid owner, Guid job, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        await CronJobStore.LockScheduleAsync(ownerDb.Connection, ownerDb.Transaction, owner, cancellationToken);
        await PauseIfFailingAsync(ownerDb, job, cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
    }

    // Under the owner's schedule lock, so it switches off and notifies once. A beat past its time limit failed too; one the user
    // stopped says nothing either way. Beats from before the last save do not count.
    internal static async Task<bool> PauseIfFailingAsync(OwnerTransaction ownerDb, Guid job, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            WITH recent AS (
                SELECT cr.run_id, cr.conversation_id, r.status<>'succeeded' AS failed, row_number() OVER (ORDER BY cr.created_at DESC, cr.run_id DESC) AS place
                FROM cron_jobs j
                JOIN cron_job_runs cr ON cr.cron_job_id=j.id AND cr.created_at >= j.updated_at
                JOIN runs r ON r.id=cr.run_id AND r.owner_user_id=cr.owner_user_id
                WHERE j.id=@job AND j.owner_user_id=@owner AND j.kind='heartbeat' AND j.paused_at IS NULL
                  AND (r.status IN ('succeeded','failed') OR (r.status='cancelled' AND cr.timed_out_at IS NOT NULL))
                ORDER BY place LIMIT @failures
            ), paused AS (
                UPDATE cron_jobs SET paused_at=clock_timestamp(), pause_reason='failures', pending_due_at=NULL, held_until=NULL,
                    revision=revision+1, updated_at=clock_timestamp()
                WHERE id=@job AND (SELECT count(*)=@failures AND bool_and(failed) FROM recent)
                RETURNING owner_user_id
            ), notified AS (
                INSERT INTO user_notification_events (owner_user_id, conversation_id, run_id, kind)
                SELECT paused.owner_user_id, recent.conversation_id, recent.run_id, 'turn_failed' FROM paused JOIN recent ON recent.place=1
                ON CONFLICT (run_id, kind) WHERE run_id IS NOT NULL DO NOTHING
            )
            SELECT EXISTS (SELECT 1 FROM paused);
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("job", job);
        command.Parameters.AddWithValue("owner", ownerDb.OwnerUserId);
        command.Parameters.AddWithValue("failures", AgentHeartbeat.FailuresBeforePause);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// Removes the owner's beats that ended before <paramref name="cutoff"/>, whole execution scopes at a time and at most
    /// <paramref name="limit"/>. Kept: the newest report, and beats with something deletion must settle first (an attachment's file,
    /// a subagent's conversation, a process not known to have ended) or a context summary; those go with the agent.
    /// </summary>
    internal static async Task<int> RemoveOldBeatsAsync(string connectionString, Guid owner, DateTime cutoff, int limit, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, owner, cancellationToken);
        Guid[] scopes;
        await using (var select = new NpgsqlCommand($"""
            SELECT scope.id
            FROM cron_jobs j
            JOIN execution_scopes scope ON scope.conversation_id=j.conversation_id AND scope.owner_user_id=j.owner_user_id AND scope.kind='isolated'
            JOIN runs root ON root.id=scope.root_run_id
            WHERE j.owner_user_id=@owner AND j.kind='heartbeat' AND root.created_at < @cutoff
              AND NOT EXISTS (SELECT 1 FROM runs r WHERE r.execution_scope_id=scope.id AND (r.completed_at IS NULL OR r.completed_at >= @cutoff))
              AND NOT EXISTS (SELECT 1 FROM conversation_wakes wake WHERE wake.execution_scope_id=scope.id AND wake.delivered_at IS NULL)
              AND NOT EXISTS (SELECT 1 FROM runs r JOIN exec_jobs job ON job.originating_run_id=r.id WHERE r.execution_scope_id=scope.id
                  AND (job.completed_at IS NULL OR (job.started_at IS NOT NULL AND job.process_settled_at IS NULL)))
              AND NOT EXISTS (SELECT 1 FROM runs r JOIN subagent_tasks task ON task.parent_run_id=r.id WHERE r.execution_scope_id=scope.id)
              AND NOT EXISTS (SELECT 1 FROM runs r JOIN conversation_compactions summary ON summary.trigger_run_id=r.id WHERE r.execution_scope_id=scope.id)
              AND NOT EXISTS (SELECT 1 FROM messages m JOIN message_attachments file ON file.message_id=m.id WHERE m.execution_scope_id=scope.id)
              AND scope.root_run_id IS DISTINCT FROM (
                  SELECT cr.run_id FROM cron_job_runs cr JOIN runs r ON r.id=cr.run_id CROSS JOIN LATERAL {FinalReplySql("r")} reply
                  WHERE cr.cron_job_id=j.id AND {ReportedSql("cr", "r", "reply")} ORDER BY cr.created_at DESC, cr.run_id DESC LIMIT 1)
            ORDER BY root.created_at, scope.id LIMIT @limit;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            select.Parameters.AddWithValue("owner", owner);
            select.Parameters.AddWithValue("cutoff", NpgsqlDbType.TimestampTz, cutoff);
            select.Parameters.AddWithValue("limit", limit);
            var found = new List<Guid>();
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) found.Add(reader.GetGuid(0));
            scopes = [.. found];
        }
        if (scopes.Length == 0) return 0;
        await using var remove = new NpgsqlCommand("""
            DELETE FROM messages WHERE execution_scope_id=ANY(@scopes) AND owner_user_id=@owner;
            DELETE FROM conversation_wakes WHERE execution_scope_id=ANY(@scopes) AND owner_user_id=@owner;
            DELETE FROM runs WHERE execution_scope_id=ANY(@scopes) AND owner_user_id=@owner;
            DELETE FROM execution_scopes WHERE id=ANY(@scopes) AND owner_user_id=@owner;
            """, ownerDb.Connection, ownerDb.Transaction);
        remove.Parameters.AddWithValue("scopes", scopes);
        remove.Parameters.AddWithValue("owner", owner);
        await remove.ExecuteNonQueryAsync(cancellationToken);
        await ownerDb.CommitAsync(cancellationToken);
        return scopes.Length;
    }
}

/// <summary>
/// Whether a due heartbeat may take its provider now (docs/execution.md#agent-heartbeat). It never takes a place someone is
/// waiting for: the provider must be up and have a place that is free for any run, and a TensorFold or llama.cpp server must not
/// be busy (<see cref="BackgroundProviderLoadGate"/>, which lets one beat through after ten minutes). The scheduler checks the owner's
/// queue itself, holds the beat otherwise, and asks again. Asked before the scheduler takes any lock, since it can call the server.
/// </summary>
internal sealed class HeartbeatAdmission(IConfiguration configuration, IProviderRegistryReader providers, RunProviderPlaces places,
    BackgroundProviderLoadGate load, ILogger<HeartbeatAdmission> logger)
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    // One heartbeat for each provider: the next one is looked at once this one has taken its place or waits.
    private static readonly string DueSql = $"""
        SELECT DISTINCT ON (c.provider_id) j.id, c.provider_id
        FROM cron_jobs j
        JOIN conversations c ON c.id=j.conversation_id AND c.owner_user_id=j.owner_user_id
        JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
        WHERE j.owner_user_id=@owner AND j.kind='heartbeat' AND {CronJobStore.AdmissibleSql}
        ORDER BY c.provider_id, j.next_run_at, j.id;
        """;

    /// <summary>The owner's due heartbeats to look at, each with whether its provider has room.</summary>
    internal async Task<IReadOnlyDictionary<Guid, bool>> CheckDueAsync(Guid owner, DateTime utcNow, CancellationToken cancellationToken)
    {
        var due = new Dictionary<Guid, Guid>();
        Dictionary<string, int> stated;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken))
        {
            await using var command = new NpgsqlCommand(DueSql + ProviderRequestsAtOnce.StatedSql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) due.Add(reader.GetGuid(0), reader.GetGuid(1));
            await reader.NextResultAsync(cancellationToken);
            stated = await ProviderRequestsAtOnce.ReadStatedAsync(reader, cancellationToken);
        }
        var room = new Dictionary<Guid, bool>();
        foreach (var (job, providerId) in due)
            try
            {
                room[job] = await providers.GetAsync(owner, providerId, cancellationToken) is { } provider
                    && places.RoomFor(provider, cancellationToken,
                        stated.TryGetValue(RunProviderPlaces.ServerKey(provider), out var requests) ? requests : null) == RunRoom.Any
                    && await load.TryAdmitAsync(provider, BackgroundProviderWorkload.Heartbeat, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && !DatabaseFailure.IsTransient(exception))
            {
                // The other jobs go on; this beat waits and is asked for again.
                room[job] = false;
                if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Heartbeat {JobId} could not check its provider; it waits", job);
            }
        return room;
    }
}
