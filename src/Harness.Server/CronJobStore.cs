using Npgsql;
using NpgsqlTypes;

internal sealed record CronRunRecord(
    Guid Id,
    string Status,
    DateTime CreatedAt,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    string? Error,
    DateTime ScheduledFor,
    DateTime? CancellationRequestedAt,
    DateTime? TimedOutAt,
    // What became of the run's reply for a job that delivers to its origin (CronDelivery): 'delivered', 'nothing' or
    // 'unavailable', with one line saying where or why; null before it is decided and for a job that does not deliver.
    string? Delivery = null,
    string? DeliveryDetail = null,
    DateTime? DeliveredAt = null);

/// <summary>Where a job was created and its results go: a web conversation, a channel (by its binding's name, never an
/// ID) or a voice binding (never spoken to), and whether that destination can still be reached.</summary>
internal sealed record CronOrigin(string Kind, string? Title, bool Available);

/// <summary>The text channel binding chosen in the Cron view to take a job's results, by its names (the Harness display name
/// and the channel's own name as Cloak last listed it; never an ID beyond the binding's own), and why it cannot take them
/// now (null when it can; <see cref="CronDelivery.BindingUnavailableSql"/>).</summary>
internal sealed record CronDeliveryBinding(Guid Id, string DisplayName, string? ChannelName, bool Thread, string? Unavailable);

/// <summary>One of the agent's bindings under "Deliver results to": offered when <c>Unavailable</c> is null (an enabled text
/// channel or thread of a server), otherwise listed with the one-line reason it is not (a forum, a direct message, a voice
/// channel, disabled), so a binding is never just missing. <c>MemoryLookupsBlocked</c>: a multi-user channel without memory
/// lookups, so the job's runs could not look memory up.</summary>
internal sealed record CronDeliveryChannel(Guid Id, string DisplayName, string? ChannelName, bool Thread, bool MemoryLookupsBlocked,
    string? Unavailable);

internal sealed record CronJobRecord(
    Guid Id,
    Guid OwnerUserId,
    Guid AgentId,
    string Prompt,
    int IntervalSeconds,
    int MaxRunDurationSeconds,
    bool Isolated,
    bool OneShot,
    DateTime NextRunAt,
    bool Pending,
    long Revision,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    Guid ProviderId,
    string ProviderName,
    string SelectedModel,
    string? ReasoningEffort,
    CronRunRecord? LastRun,
    // The job's fixed node (companion specification 17.2). Null is Harness. Only the web routes set
    // it: cron_edit has no node field, and its payload never carries one.
    Guid? NodeId = null,
    // The job's private conversation: its occurrences' transcript. Web routes only (the Cron view's run history).
    Guid ConversationId = default,
    // Why the scheduler holds a due occurrence: 'provider' while the job's provider is disabled or no longer serves
    // conversations; null when nothing holds it. Web routes only.
    string? Held = null,
    // A one-shot job whose single occurrence was already admitted: it has no next run and awaits removal.
    bool OneShotAdmitted = false,
    DateTime? PausedAt = null,
    // A calendar schedule (a wall-clock time in the instance zone on the chosen weekdays, bit 0 Monday .. bit 6 Sunday);
    // both null for an interval schedule.
    TimeOnly? LocalTime = null,
    int? Weekdays = null,
    bool DeliverToOrigin = false,
    CronOrigin? Origin = null,
    // The channel binding chosen in the Cron view to take the results instead (never together with DeliverToOrigin).
    CronDeliveryBinding? DeliveryBinding = null,
    // Set for an agent's heartbeat (AgentHeartbeat.cs): what it has beside an interval job's fields.
    CronHeartbeat? Heartbeat = null);

internal sealed record CronJobInput(
    string Prompt,
    int IntervalSeconds,
    int MaxRunDurationSeconds,
    bool Isolated,
    bool OneShot,
    ProviderConfig Provider,
    string Model,
    string? ReasoningEffort,
    NodeSelectionField Node = default,
    // The next run, chosen by the user (web routes); null keeps the rule: one interval from now on creation or an
    // interval change, otherwise the stored time.
    DateTime? NextRunAt = null,
    // A calendar schedule replaces the interval's cadence (IntervalSeconds stays stored); CalendarSet says whether the
    // two fields were given at all (an edit that leaves them out keeps the job's schedule kind).
    TimeOnly? LocalTime = null,
    int? Weekdays = null,
    bool CalendarSet = false,
    // Where results go. Both null keep the job's setting (on creation: the origin, when there is one). Otherwise the
    // destination is DeliveryBindingId when given (a text channel binding of the job's agent, validated here), else the
    // origin when DeliverToOrigin is true, else nowhere (Run history only).
    bool? DeliverToOrigin = null,
    Guid? DeliveryBindingId = null,
    // Creation only: the run whose cron_edit call created the job. Its conversation is the job's origin, with the inbound
    // event of that turn in a channel; a job created inside a scheduled run inherits that job's origin, and one created by
    // a subagent has none (its conversation is not one people read).
    Guid? OriginRunId = null);

internal enum CronMutationStatus
{
    Succeeded,
    NotFound,
    Conflict,
    Active,
    Unavailable,
    Paused,
    // The request named a destination the job cannot have; Error says why and Code is the API's code.
    Invalid,
    // The job is an agent's heartbeat: only the agent's own settings change it (HeartbeatStore).
    Heartbeat
}

internal sealed record CronMutationResult(CronMutationStatus Status, CronJobRecord? Job = null, string? Error = null, string? Code = null);

internal sealed record CronToolPage(IReadOnlyList<CronJobRecord> Jobs, bool HasMore);
internal sealed record CronRetirementCursor(Guid Owner, DateTime CreatedAt, Guid Id);
// Failure: the transient database failure that ended the attempt, whether or not its deletion had committed.
internal sealed record CronRetirementAttempt(CronRetirementCursor Cursor, CronMutationStatus Outcome, Exception? Failure = null);

internal sealed record CronSchedulerAction(
    bool Progressed,
    Guid? QueuedRunId = null,
    Guid? CancelledRunId = null,
    Guid? OwnerUserId = null,
    Guid? ConversationId = null);

internal sealed class CronJobStore(IConfiguration configuration, ConversationDeletionSettlement deletion, TimeZoneInfo? calendarZone = null)
{
    // Calendar schedules are wall-clock times of the instance's zone (InstanceTimeZone); tests name a zone.
    private readonly TimeZoneInfo _zone = calendarZone ?? InstanceTimeZone.Current.Zone;

    // A run's delivery as people read it (aliases cr, sent): the decision, corrected by what the channel outbox then did
    // with the message (still queued, or refused or lost). The outbox's error is a sentence of its own, so it follows a
    // full stop (the page prefixes "Could not be delivered: ", and two colons in a row read as one chained clause).
    private const string DeliveryJoinSql = "LEFT JOIN channel_outbox sent ON sent.source_cron_run_id=cr.run_id";
    private const string DeliveryColumnsSql = """
        CASE WHEN sent.status IN ('failed','rejected','indeterminate') THEN 'unavailable' ELSE cr.delivery END AS delivery,
               CASE WHEN sent.status IN ('failed','rejected','indeterminate')
                        THEN left('The channel message was not sent. ' || COALESCE(sent.last_error, 'Its state: ' || sent.status || '.'), 500)
                    WHEN sent.status IN ('queued','sending') THEN 'Queued for the channel.'
                    ELSE cr.delivery_detail END AS delivery_detail,
               cr.delivered_at
        """;

    // One job with its latest run, as every reader selects it (ReadJob). Aliases: j the job, c its conversation, p its provider.
    private static readonly string JobSelectSql = $$"""
        SELECT j.id, j.owner_user_id, j.agent_id, j.prompt,
               j.interval_seconds, j.max_run_duration_seconds, j.isolated, j.one_shot,
               j.next_run_at, j.pending_due_at IS NOT NULL, j.revision,
               j.created_at, j.updated_at,
               c.provider_id, p.name, c.selected_model, c.reasoning_effort,
               latest.run_id, latest.status, latest.created_at, latest.started_at,
               latest.completed_at, latest.error, latest.scheduled_for,
               latest.cancellation_requested_at, latest.timed_out_at, j.node_id, j.conversation_id,
               NOT (p.enabled AND {{ProviderUsage.ServesConversationsSql("p")}}), j.one_shot_run_id IS NOT NULL,
               j.paused_at, j.local_time, j.weekdays, j.deliver_to_origin,
               CASE WHEN j.origin_event_id IS NOT NULL AND COALESCE(origin_binding.channel_mode, origin_event.channel_mode) = 'voice' THEN 'voice'
                    WHEN j.origin_event_id IS NOT NULL THEN 'channel'
                    WHEN j.origin_conversation_id IS NOT NULL OR j.deliver_to_origin THEN 'conversation' END,
               COALESCE(origin_binding.display_name, origin_conversation.title),
               origin_conversation.id IS NOT NULL AND (j.origin_event_id IS NULL OR {{CronDelivery.ChannelReachableSql("origin_event", "origin_binding")}}),
               latest.delivery, latest.delivery_detail, latest.delivered_at,
               j.delivery_binding_id, target.display_name, target.native_conversation_name, target.native_thread_id IS NOT NULL,
               {{CronDelivery.BindingUnavailableSql("target", "target_route", "j.agent_id")}},
               j.kind='heartbeat', j.active_from, j.active_until, j.active_days, j.held_until, j.pause_reason,
               CASE WHEN j.deliver_to_origin THEN j.origin_conversation_id END
        FROM cron_jobs j
        INNER JOIN conversations c
            ON c.id=j.conversation_id AND c.owner_user_id=j.owner_user_id
        INNER JOIN providers p
            ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
        LEFT JOIN conversations origin_conversation
            ON origin_conversation.id=j.origin_conversation_id AND origin_conversation.owner_user_id=j.owner_user_id
        LEFT JOIN channel_inbound_events origin_event
            ON origin_event.id=j.origin_event_id AND origin_event.owner_user_id=j.owner_user_id
        LEFT JOIN channel_bindings origin_binding
            ON origin_binding.id=origin_event.binding_id AND origin_binding.owner_user_id=j.owner_user_id
        LEFT JOIN channel_bindings target
            ON target.id=j.delivery_binding_id AND target.owner_user_id=j.owner_user_id
        LEFT JOIN channel_routes target_route
            ON target_route.binding_id=target.id AND target_route.owner_user_id=j.owner_user_id
        LEFT JOIN LATERAL (
            SELECT r.id AS run_id, r.status, r.created_at, r.started_at,
                   r.completed_at, r.error, cr.scheduled_for,
                   cr.cancellation_requested_at, cr.timed_out_at, {{DeliveryColumnsSql}}
            FROM cron_job_runs cr
            INNER JOIN runs r
                ON r.id=cr.run_id AND r.owner_user_id=cr.owner_user_id
            {{DeliveryJoinSql}}
            WHERE cr.cron_job_id=j.id
            ORDER BY cr.created_at DESC, cr.run_id DESC
            LIMIT 1
        ) latest ON TRUE
        """;

    // Each owner's schedule is serialized on its own key (hashtext of the owner): every taker works inside one
    // owner, so one owner's job or agent deletion never stalls another owner's scheduling. A hash collision only
    // serializes two owners, as the former single key serialized all of them.
    private const int ScheduleLockNamespace = 1_214_715;
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<IReadOnlyList<CronJobRecord>?> ListAsync(
        Guid ownerUserId,
        Guid agentId,
        CancellationToken cancellationToken)
    {
        var sql = $$"""
            SELECT EXISTS (
                SELECT 1 FROM agents WHERE id=@agent_id AND owner_user_id=@owner_user_id);

            {{JobSelectSql}}
            WHERE j.owner_user_id=@owner_user_id AND j.agent_id=@agent_id
            ORDER BY j.created_at, j.id;
            """;

        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return null;

        var jobs = new List<CronJobRecord>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(ReadJob(reader));
        return jobs;
    }

    internal async Task<CronMutationResult> CreateAsync(
        Guid ownerUserId,
        Guid agentId,
        CronJobInput input,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var jobId = Guid.NewGuid();
        var conversationId = Guid.NewGuid();
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockScheduleAsync(connection, transaction, ownerDb.OwnerUserId, cancellationToken);
        if (!await LockProviderSnapshotAsync(
                connection, transaction, ownerUserId, input.Provider, cancellationToken))
            return new(CronMutationStatus.Conflict);

        await using (var command = new NpgsqlCommand("""
            INSERT INTO conversations (
                id, owner_user_id, agent_id, title, provider_id, selected_model,
                reasoning_effort)
            SELECT @conversation_id, @owner_user_id, id, 'Scheduled job',
                   @provider_id, @model, @reasoning_effort
            FROM agents
            WHERE id=@agent_id AND owner_user_id=@owner_user_id;
            """, connection, transaction))
        {
            AddDefinitionParameters(command, ownerUserId, agentId, conversationId, input);
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                return new(CronMutationStatus.NotFound);
        }
        if (input.DeliveryBindingId is { } chosen
            && await DeliveryBindingErrorAsync(connection, transaction, ownerUserId, agentId, chosen, cancellationToken) is { } refused)
            return refused;

        await using (var command = new NpgsqlCommand("""
            INSERT INTO cron_jobs (
                id, owner_user_id, agent_id, conversation_id, prompt,
                interval_seconds, max_run_duration_seconds, isolated, one_shot,
                next_run_at, node_id, local_time, weekdays,
                origin_conversation_id, origin_event_id, deliver_to_origin, delivery_binding_id)
            SELECT
                @id, @owner_user_id, @agent_id, @conversation_id, @prompt,
                @interval_seconds, @max_run_duration_seconds, @isolated, @one_shot,
                @next_run_at, CASE WHEN @node_set THEN @node_id END, @local_time, @weekdays,
                origin.id, origin_event.id,
                -- Results are never spoken into a voice conversation; a chosen binding takes them instead of the origin.
                @deliver AND @binding::uuid IS NULL AND origin.id IS NOT NULL AND COALESCE(origin_event.channel_mode, 'text') <> 'voice',
                @binding
            FROM (SELECT 1) one
            LEFT JOIN runs creating ON creating.id=@origin_run AND creating.owner_user_id=@owner_user_id
            LEFT JOIN cron_jobs creator ON creator.conversation_id=creating.conversation_id AND creator.owner_user_id=@owner_user_id
            LEFT JOIN conversations origin ON origin.owner_user_id=@owner_user_id
                AND origin.id=CASE WHEN creator.id IS NULL THEN creating.conversation_id ELSE creator.origin_conversation_id END
                AND NOT EXISTS (SELECT 1 FROM team_members member WHERE member.conversation_id=origin.id)
            LEFT JOIN channel_inbound_events origin_event ON origin_event.owner_user_id=@owner_user_id AND origin.id IS NOT NULL
                AND origin_event.id=CASE WHEN creator.id IS NULL THEN creating.channel_origin_event_id ELSE creator.origin_event_id END;
            """, connection, transaction))
        {
            AddDefinitionParameters(command, ownerUserId, agentId, conversationId, input);
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue(
                "next_run_at", NpgsqlDbType.TimestampTz, FirstRun(input, utcNow));
            command.Parameters.Add("origin_run", NpgsqlDbType.Uuid).Value = (object?)input.OriginRunId ?? DBNull.Value;
            // A job created from a conversation delivers to it unless told otherwise.
            command.Parameters.AddWithValue("deliver", input.DeliverToOrigin ?? true);
            command.Parameters.Add("binding", NpgsqlDbType.Uuid).Value = (object?)input.DeliveryBindingId ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        var created = await GetAsync(ownerUserId, jobId, cancellationToken);
        return created is null
            ? new(CronMutationStatus.NotFound)
            : new(CronMutationStatus.Succeeded, created);
    }

    internal const string CalendarNextRunError = "A calendar schedule sets its own next run; leave Next run out.";

    internal async Task<CronMutationResult> UpdateAsync(
        Guid ownerUserId,
        Guid jobId,
        long expectedRevision,
        CronJobInput input,
        DateTime utcNow,
        CancellationToken cancellationToken,
        Guid? expectedAgentId = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Before the job row: a scheduler pass admitting this job's occurrence holds it until the run is committed, so the
        // active-run check below reads a snapshot that has that run.
        await LockScheduleAsync(connection, transaction, ownerDb.OwnerUserId, cancellationToken);
        if (await IsHeartbeatAsync(connection, ownerUserId, jobId, cancellationToken)) return new(CronMutationStatus.Heartbeat);
        await using var lockJob = new NpgsqlCommand("""
            SELECT agent_id, conversation_id, interval_seconds, isolated,
                   next_run_at, revision, local_time, weekdays, delivery_binding_id,
                   EXISTS (
                       SELECT 1 FROM cron_job_runs cr
                       INNER JOIN runs r ON r.id=cr.run_id
                       WHERE cr.cron_job_id=cron_jobs.id
                         AND r.status IN ('queued','running'))
            FROM cron_jobs
            WHERE id=@id AND owner_user_id=@owner_user_id
            FOR UPDATE;
            """, connection, transaction);
        lockJob.Parameters.AddWithValue("id", jobId);
        lockJob.Parameters.AddWithValue("owner_user_id", ownerUserId);
        Guid agentId;
        Guid conversationId;
        int oldInterval;
        DateTime oldNextRunAt;
        long revision;
        bool active;
        TimeOnly? oldLocalTime;
        int? oldWeekdays;
        Guid? oldBinding;
        await using (var reader = await lockJob.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new(CronMutationStatus.NotFound);
            agentId = reader.GetGuid(0);
            conversationId = reader.GetGuid(1);
            oldInterval = reader.GetInt32(2);
            oldNextRunAt = reader.GetDateTime(4);
            revision = reader.GetInt64(5);
            oldLocalTime = reader.IsDBNull(6) ? null : TimeOnly.FromTimeSpan(reader.GetTimeSpan(6));
            oldWeekdays = reader.IsDBNull(7) ? null : (int)reader.GetInt16(7);
            oldBinding = reader.IsDBNull(8) ? null : reader.GetGuid(8);
            active = reader.GetBoolean(9);
        }
        // An edit that names no calendar fields keeps the job's schedule kind.
        if (!input.CalendarSet) input = input with { LocalTime = oldLocalTime, Weekdays = oldWeekdays };
        if (expectedAgentId is not null && agentId != expectedAgentId)
            return new(CronMutationStatus.NotFound);
        if (active) return new(CronMutationStatus.Active);
        if (revision != expectedRevision) return new(CronMutationStatus.Conflict);
        // Also when the edit named no schedule and the job keeps its calendar.
        if (input.LocalTime is not null && input.NextRunAt is not null)
            return new(CronMutationStatus.Invalid, Error: CalendarNextRunError);
        if (!await LockProviderSnapshotAsync(
                connection, transaction, ownerUserId, input.Provider, cancellationToken))
            return new(CronMutationStatus.Conflict);
        // A newly chosen binding must be one this job can post to now; keeping the current one is not re-checked, so an
        // edit of other fields still saves while it is unreachable (each delivery says why).
        if (input.DeliveryBindingId is { } chosen && chosen != oldBinding
            && await DeliveryBindingErrorAsync(connection, transaction, ownerUserId, agentId, chosen, cancellationToken) is { } refused)
            return refused;

        var scheduleUnchanged = oldInterval == input.IntervalSeconds && oldLocalTime == input.LocalTime && oldWeekdays == input.Weekdays;
        var nextRunAt = input.NextRunAt ?? (scheduleUnchanged ? oldNextRunAt : FirstRun(input, utcNow));
        await using (var command = new NpgsqlCommand($$"""
            UPDATE conversations
            SET provider_id=@provider_id,
                selected_model=@model,
                reasoning_effort=@reasoning_effort
            WHERE id=@conversation_id AND owner_user_id=@owner_user_id;

            UPDATE cron_jobs
            SET prompt=@prompt,
                interval_seconds=@interval_seconds,
                max_run_duration_seconds=@max_run_duration_seconds,
                isolated=@isolated,
                one_shot=@one_shot,
                one_shot_run_id=CASE WHEN @one_shot THEN one_shot_run_id ELSE NULL END,
                node_id=CASE WHEN @node_set THEN @node_id ELSE node_id END,
                next_run_at=@next_run_at,
                pending_due_at=NULL,
                local_time=@local_time,
                weekdays=@weekdays,
                revision=revision + 1,
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner_user_id;

            -- A new destination takes only results that end from now on: runs that ended while delivery was off, or while it
            -- went elsewhere and still wait (a busy conversation, the five-minute channel spacing), stay in Run history. A
            -- result is never posted to a place its run was not told about, nor one whose memory rule it did not run under.
            UPDATE cron_job_runs SET delivery='nothing', delivered_at=clock_timestamp(),
                delivery_detail=CASE WHEN delivering THEN 'Where results go changed after this run ended.' ELSE 'Delivery was off when this run ended.' END
            FROM (SELECT {{CronDelivery.DeliversSql("j")}} AS delivering FROM cron_jobs j
                  WHERE j.id=@id AND (j.delivery_binding_id IS DISTINCT FROM @binding::uuid
                      OR (@binding::uuid IS NULL AND j.deliver_to_origin <> @deliver))) current
            WHERE cron_job_id=@id AND delivery IS NULL AND @deliver_set AND (@deliver OR @binding::uuid IS NOT NULL);
            -- One destination: a chosen binding, or the origin. The origin never without one, nor for a job created in a
            -- voice conversation (results are never spoken); the tool and the API refuse those with the reason before this.
            UPDATE cron_jobs j SET deliver_to_origin=@deliver AND @binding::uuid IS NULL AND j.origin_conversation_id IS NOT NULL
                AND COALESCE((SELECT e.channel_mode FROM channel_inbound_events e WHERE e.id=j.origin_event_id), 'text') <> 'voice',
                delivery_binding_id=@binding
            WHERE j.id=@id AND j.owner_user_id=@owner_user_id AND @deliver_set;
            """, connection, transaction))
        {
            AddDefinitionParameters(command, ownerUserId, agentId, conversationId, input);
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue("next_run_at", NpgsqlDbType.TimestampTz, nextRunAt);
            command.Parameters.AddWithValue("deliver_set", input.DeliverToOrigin is not null || input.DeliveryBindingId is not null);
            command.Parameters.AddWithValue("deliver", input.DeliverToOrigin ?? false);
            command.Parameters.Add("binding", NpgsqlDbType.Uuid).Value = (object?)input.DeliveryBindingId ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        var updated = await GetAsync(ownerUserId, jobId, cancellationToken);
        return updated is null
            ? new(CronMutationStatus.NotFound)
            : new(CronMutationStatus.Succeeded, updated);
    }

    internal async Task<CronMutationStatus> DeleteAsync(Guid ownerUserId, Guid jobId, CancellationToken cancellationToken,
        long? expectedRevision = null, Guid? expectedAgentId = null)
    {
        Guid? conversation = null;
        long revision = 0;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken))
        {
            await using var command = new NpgsqlCommand(
                "SELECT conversation_id,agent_id,revision,kind='heartbeat' FROM cron_jobs WHERE id=@job AND owner_user_id=@owner", ownerDb.Connection);
            command.Parameters.AddWithValue("job", jobId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                if (expectedAgentId is { } expected && reader.GetGuid(1) != expected) return CronMutationStatus.NotFound;
                if (reader.GetBoolean(3)) return CronMutationStatus.Heartbeat;
                conversation = reader.GetGuid(0);
                revision = reader.GetInt64(2);
            }
        }
        var alias = new RunExecutionSettlement.DeletionAlias(RunExecutionSettlement.DeletionAliasNamespace.CronJob, jobId);
        if (conversation is null)
            return MutationStatus(await deletion.RecoverMissingAliasAsync(ownerUserId, alias, cancellationToken));
        var target = conversation.Value;
        var result = await deletion.ExecuteConversationAsync(ownerUserId, target,
            (lease, commit, token) => DeletePhaseAsync(lease, ownerUserId, jobId, target,
                expectedRevision ?? revision, commit, false, token), cancellationToken,
            alias);
        return MutationStatus(result);
    }

    /// <summary>A finished one-shot job stays this many days, so its result can still be looked up, then is retired.</summary>
    internal const int FinishedOneShotDays = 3;

    // One retirement per call, of a job whose runs all ended before the cutoff. A pass walks owners in order, every account since this is deletion cleanup,
    // and each owner's jobs in order; the cursor keeps a failed job from being selected again in the pass.
    internal async Task<CronRetirementAttempt?> RetireNextOneShotAsync(CronRetirementCursor? afterCursor,
        DateTime endedBefore, CancellationToken cancellationToken)
    {
        foreach (var owner in await AccountDirectory.OwnersWithCronJobsAsync(_connectionString, active: false, cancellationToken))
        {
            if (afterCursor is not null && owner.CompareTo(afterCursor.Owner) < 0) continue;
            Guid job;
            Guid conversation;
            long revision;
            CronRetirementCursor cursor;
            await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, cancellationToken))
            {
                await using var command = new NpgsqlCommand($$"""
                    SELECT j.id,j.conversation_id,j.revision,j.created_at FROM cron_jobs j
                    WHERE j.owner_user_id=@owner AND {{FinishedOneShotSql}}
                      AND NOT EXISTS (
                          SELECT 1 FROM cron_job_runs recent INNER JOIN runs ended ON ended.id=recent.run_id
                          WHERE recent.cron_job_id=j.id AND COALESCE(ended.completed_at,ended.created_at)>=@ended_before)
                      AND (@after_created IS NULL OR (j.created_at,j.id)>(@after_created,@after_id))
                    ORDER BY j.created_at,j.id LIMIT 1;
                    """, ownerDb.Connection);
                var resume = afterCursor?.Owner == owner ? afterCursor : null;
                command.Parameters.AddWithValue("owner", owner);
                command.Parameters.AddWithValue("ended_before", NpgsqlDbType.TimestampTz, endedBefore);
                command.Parameters.Add("after_created", NpgsqlDbType.TimestampTz).Value = (object?)resume?.CreatedAt ?? DBNull.Value;
                command.Parameters.Add("after_id", NpgsqlDbType.Uuid).Value = (object?)resume?.Id ?? DBNull.Value;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) continue;
                job = reader.GetGuid(0); conversation = reader.GetGuid(1);
                revision = reader.GetInt64(2); cursor = new(owner, reader.GetDateTime(3), job);
            }
            try
            {
                var result = await deletion.ExecuteConversationAsync(owner, conversation,
                    (lease, commit, token) => DeletePhaseAsync(lease, owner, job, conversation, revision, commit, true, token),
                    cancellationToken, new(RunExecutionSettlement.DeletionAliasNamespace.CronJob, job));
                return new(cursor, MutationStatus(result));
            }
            catch (Exception exception) when (DatabaseFailure.IsTransient(exception))
            {
                return new(cursor, CronMutationStatus.Unavailable, exception);
            }
        }
        return null;
    }

    internal IReadOnlyList<RunExecutionSettlement.DeletionAliasRecovery> SnapshotRetirementRecoveries() =>
        deletion.SnapshotCronRecoveries();

    internal async Task<CronMutationStatus> RecoverRetirementAsync(RunExecutionSettlement.DeletionAliasRecovery recovery,
        CancellationToken token)
    {
        // This is old-control settlement only. It never authorizes deleting a
        // changed/current job; canonical eligibility is a separate operation.
        var result = await deletion.RecoverAliasOnlyAsync(recovery, token);
        return result == ConversationDeletionStatus.NotFound ? CronMutationStatus.Succeeded : MutationStatus(result);
    }

    private async Task<ConversationDeletionStatus> DeletePhaseAsync(RunExecutionSettlement.DeletionLease lease,
        Guid ownerUserId, Guid jobId, Guid conversationId, long expectedRevision,
        bool commitDeletion, bool requireFinished, CancellationToken cancellationToken)
    {
        if (lease.RootConversationId != conversationId) return ConversationDeletionStatus.Conflict;
        var expectedAgentId = lease.AgentId;
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockScheduleAsync(connection, transaction, ownerDb.OwnerUserId, cancellationToken);
        var eligibility = requireFinished ? FinishedOneShotSql : "TRUE";
        await using (var command = new NpgsqlCommand($$"""
            SELECT j.conversation_id,j.agent_id,j.revision,{{eligibility}}
            FROM cron_jobs j WHERE j.id=@job AND j.owner_user_id=@owner FOR UPDATE OF j;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("job", jobId); command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return ConversationDeletionStatus.NotFound;
            if (reader.GetGuid(0) != conversationId || reader.GetGuid(1) != expectedAgentId || reader.GetInt64(2) != expectedRevision)
                return ConversationDeletionStatus.Conflict;
            if (requireFinished && !reader.GetBoolean(3)) return ConversationDeletionStatus.Active;
        }
        // The team locks before the conversation's row (SubagentStore.LockTeamsAsync): a scheduled root can lead a team.
        await SubagentStore.LockTeamsAsync(connection, transaction, [conversationId, .. await SubagentStore.TeamsReachedAsync(
            connection, transaction, ownerUserId, [conversationId], cancellationToken)], cancellationToken);
        var admission = await deletion.LockRootAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
        if (admission.Status != ConversationDeletionStatus.Confirmed) return admission.Status;
        if (admission.AgentId != expectedAgentId) return ConversationDeletionStatus.Conflict;
        await using (var active = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM runs WHERE conversation_id=@conversation AND owner_user_id=@owner
                    AND status IN ('queued','running'))
                OR EXISTS (SELECT 1 FROM exec_jobs WHERE conversation_id=@conversation AND owner_user_id=@owner
                    AND (status IN ('queued','running') OR (started_at IS NOT NULL AND process_settled_at IS NULL)))
                OR {SubagentStore.UnfinishedBelowSql("@conversation", reports: false)};
            """, connection, transaction))
        {
            active.Parameters.AddWithValue("conversation", conversationId); active.Parameters.AddWithValue("owner", ownerUserId);
            if (await active.ExecuteScalarAsync(cancellationToken) is true) return ConversationDeletionStatus.Active;
        }
        // Retirement eligibility can change while row-lock admission waited.
        if (requireFinished)
        {
            await using var ready = new NpgsqlCommand($$"""
                SELECT {{FinishedOneShotSql}} FROM cron_jobs j WHERE j.id=@job;
                """, connection, transaction);
            ready.Parameters.AddWithValue("job", jobId);
            if (await ready.ExecuteScalarAsync(cancellationToken) is not true) return ConversationDeletionStatus.Active;
        }
        if (commitDeletion)
        {
            // The delete cascades to these rows in the order they were written. Locking them first, each table in its lock order,
            // keeps it from holding one row while it waits for another that an outbox expiry or a run's settlement holds.
            await ChannelOutboxStore.LockConversationDeliveryAsync(connection, transaction, ownerUserId, [conversationId], cancellationToken);
            await ConversationWakeStore.LockConversationRunsAndWakesAsync(connection, transaction, ownerUserId, [conversationId], cancellationToken);
            await using var command = new NpgsqlCommand("DELETE FROM conversations WHERE id=@id AND owner_user_id=@owner", connection, transaction) { CommandTimeout = ConversationBranchSchema.DeleteTimeoutSeconds };
            command.Parameters.AddWithValue("id", conversationId); command.Parameters.AddWithValue("owner", ownerUserId);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException("Admitted scheduled conversation disappeared before deletion.");
        }
        await transaction.CommitAsync(cancellationToken);
        return ConversationDeletionStatus.Confirmed;
    }

    private static CronMutationStatus MutationStatus(ConversationDeletionStatus outcome) => outcome switch
    {
        ConversationDeletionStatus.Confirmed => CronMutationStatus.Succeeded,
        ConversationDeletionStatus.NotFound => CronMutationStatus.NotFound,
        ConversationDeletionStatus.Conflict => CronMutationStatus.Conflict,
        ConversationDeletionStatus.Active => CronMutationStatus.Active,
        ConversationDeletionStatus.Unavailable => CronMutationStatus.Unavailable,
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    // Jobs that can still run come first, in creation order; finished one-shots follow, the latest first.
    internal async Task<CronToolPage?> ListForToolAsync(
        Guid ownerUserId,
        Guid agentId,
        CronTools.ListArguments arguments,
        CancellationToken cancellationToken)
    {
        var sql = $$"""
            SELECT EXISTS (
                SELECT 1 FROM agents WHERE id=@agent_id AND owner_user_id=@owner_user_id);

            {{JobSelectSql}}
            WHERE j.owner_user_id=@owner_user_id AND j.agent_id=@agent_id
              AND (@job_id IS NULL OR j.id=@job_id)
            ORDER BY (j.one_shot_run_id IS NOT NULL AND latest.completed_at IS NOT NULL),
                CASE WHEN j.one_shot_run_id IS NOT NULL THEN latest.completed_at END DESC NULLS LAST, j.created_at, j.id
            LIMIT @limit OFFSET @offset;
            """;

        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.Add("job_id", NpgsqlDbType.Uuid).Value =
            (object?)arguments.JobId ?? DBNull.Value;
        command.Parameters.AddWithValue(
            "limit", arguments.JobId is null ? arguments.Limit + 1 : 1);
        command.Parameters.AddWithValue("offset", arguments.JobId is null ? arguments.Offset : 0);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return null;

        var jobs = new List<CronJobRecord>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) jobs.Add(ReadJob(reader));
        var hasMore = arguments.JobId is null && jobs.Count > arguments.Limit;
        if (hasMore) jobs.RemoveAt(jobs.Count - 1);
        return new(jobs, hasMore);
    }

    internal async Task<CronSchedulerAction?> CancelActiveAsync(
        Guid ownerUserId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        Guid conversationId;
        await using (var command = new NpgsqlCommand("""
            SELECT conversation_id
            FROM cron_jobs
            WHERE id=@id AND owner_user_id=@owner_user_id
            FOR UPDATE;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue("owner_user_id", ownerUserId);
            var value = await command.ExecuteScalarAsync(cancellationToken);
            if (value is null) return null;
            conversationId = (Guid)value;
        }

        Guid runId;
        DateTime? startedAt;
        await using (var command = new NpgsqlCommand("""
            SELECT r.id, r.started_at
            FROM cron_job_runs cr
            INNER JOIN runs r ON r.id=cr.run_id
            WHERE cr.cron_job_id=@id AND r.status IN ('queued','running')
            ORDER BY cr.created_at DESC, cr.run_id DESC
            LIMIT 1
            FOR UPDATE OF r;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", jobId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new CronSchedulerAction(false);
            runId = reader.GetGuid(0);
            startedAt = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
        }

        await using (var command = new NpgsqlCommand("""
            UPDATE cron_jobs SET pending_due_at=NULL WHERE id=@job_id;

            UPDATE cron_job_runs
            SET cancellation_requested_at=GREATEST(clock_timestamp(), created_at)
            WHERE run_id=@run_id AND cancellation_requested_at IS NULL;

            UPDATE tool_executions
            SET status='execution_failed',
                completed_at=GREATEST(clock_timestamp(), COALESCE(started_at, requested_at)),
                error=CASE status
                    WHEN 'pending' THEN 'Scheduled run was cancelled before this tool began.'
                    ELSE 'Scheduled run was cancelled while this tool was executing.'
                END,
                provider_result_content = CASE
                    WHEN provider_turn_id IS NULL THEN provider_result_content
                    ELSE jsonb_build_object('error', CASE status
                        WHEN 'pending' THEN 'Scheduled run was cancelled before this tool began.'
                        ELSE 'Scheduled run was cancelled while this tool was executing.'
                    END)::text
                END
            WHERE run_id=@run_id AND owner_user_id=@owner_user_id
              AND status IN ('pending','running');

            UPDATE runs
            SET status='cancelled',
                completed_at=GREATEST(clock_timestamp(), COALESCE(started_at, created_at)),
                error=NULL
            WHERE id=@run_id AND owner_user_id=@owner_user_id
              AND status='queued';

            UPDATE execution_scopes
            SET provider_continuation_id=NULL,
                provider_continuation_fingerprint=NULL,
                autonomous_epoch=autonomous_epoch+1
            WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run_id)
                AND conversation_id=@conversation_id AND owner_user_id=@owner_user_id;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("job_id", jobId);
            command.Parameters.AddWithValue("run_id", runId);
            command.Parameters.AddWithValue("owner_user_id", ownerUserId);
            command.Parameters.AddWithValue("conversation_id", conversationId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(true, CancelledRunId: startedAt is null ? null : runId,
            OwnerUserId: ownerUserId, ConversationId: conversationId);
    }

    internal sealed record CronRunSummary(Guid Id, string Status, DateTime ScheduledFor, DateTime? StartedAt, DateTime? CompletedAt,
        string? Error, bool TimedOut, string? Delivery, string? DeliveryDetail, DateTime? DeliveredAt);

    /// <summary>The job's newest runs (at most 50, newest first) with what became of each reply; null when the job is not the owner's.</summary>
    internal async Task<IReadOnlyList<CronRunSummary>?> ListRunsAsync(Guid ownerUserId, Guid jobId, CancellationToken cancellationToken, int limit = 50)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM cron_jobs WHERE id=@job AND owner_user_id=@owner);
            SELECT r.id, r.status, cr.scheduled_for, r.started_at, r.completed_at, r.error, cr.timed_out_at IS NOT NULL,
                   {DeliveryColumnsSql}
            FROM cron_job_runs cr JOIN runs r ON r.id=cr.run_id AND r.owner_user_id=cr.owner_user_id
            {DeliveryJoinSql}
            WHERE cr.cron_job_id=@job AND cr.owner_user_id=@owner
            ORDER BY cr.created_at DESC, cr.run_id DESC LIMIT @limit;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("job", jobId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("limit", limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return null;
        await reader.NextResultAsync(cancellationToken);
        var runs = new List<CronRunSummary>();
        while (await reader.ReadAsync(cancellationToken))
            runs.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetDateTime(2),
                reader.IsDBNull(3) ? null : reader.GetDateTime(3), reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetDateTime(9)));
        return runs;
    }

    /// <summary>The final replies of the owner's ended runs, by run, each cut to its first <paramref name="maximum"/> characters.</summary>
    internal async Task<IReadOnlyDictionary<Guid, string>> ReadRepliesAsync(Guid ownerUserId, Guid[] runs, int maximum,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT ON (m.run_id) m.run_id, left(m.content, @maximum)
            FROM messages m JOIN runs r ON r.id=m.run_id
            WHERE m.run_id=ANY(@runs) AND m.owner_user_id=@owner AND m.role='assistant' AND r.completed_at IS NOT NULL
            ORDER BY m.run_id, m.run_sequence DESC, m.id DESC;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("runs", runs);
        command.Parameters.AddWithValue("maximum", maximum);
        command.Parameters.AddWithValue("owner", ownerUserId);
        var replies = new Dictionary<Guid, string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) replies[reader.GetGuid(0)] = reader.GetString(1);
        return replies;
    }

    // The first run of a new or rescheduled job: the chosen instant (interval jobs only), the calendar's next occurrence,
    // or one interval from now.
    private DateTime FirstRun(CronJobInput input, DateTime utcNow) =>
        input.LocalTime is { } time && input.Weekdays is { } days ? CronSchedule.NextCalendarOccurrence(utcNow, time, days, _zone)
            : input.NextRunAt ?? utcNow.AddSeconds(input.IntervalSeconds);

    /// <summary>Pauses or resumes a job. Paused, nothing is admitted (a run in progress finishes, a waiting occurrence is
    /// dropped); resumed, a next run that passed meanwhile becomes the schedule's next one, so no missed run is made up.
    /// Neither is a definition edit: the revision stays. Conflict when the job is already in that state.</summary>
    internal async Task<CronMutationStatus> SetPausedAsync(Guid ownerUserId, Guid jobId, bool paused, DateTime utcNow,
        CancellationToken cancellationToken, Guid? expectedAgentId = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockScheduleAsync(connection, transaction, ownerDb.OwnerUserId, cancellationToken);
        if (await IsHeartbeatAsync(connection, ownerUserId, jobId, cancellationToken)) return CronMutationStatus.Heartbeat;
        int interval;
        DateTime nextRunAt;
        TimeOnly? localTime;
        int? weekdays;
        await using (var command = new NpgsqlCommand(
            "SELECT agent_id, paused_at IS NOT NULL, interval_seconds, next_run_at, local_time, weekdays FROM cron_jobs WHERE id=@id AND owner_user_id=@owner FOR UPDATE",
            connection, transaction))
        {
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || (expectedAgentId is { } agent && reader.GetGuid(0) != agent))
                return CronMutationStatus.NotFound;
            if (reader.GetBoolean(1) == paused) return CronMutationStatus.Conflict;
            interval = reader.GetInt32(2);
            nextRunAt = reader.GetDateTime(3);
            localTime = reader.IsDBNull(4) ? null : TimeOnly.FromTimeSpan(reader.GetTimeSpan(4));
            weekdays = reader.IsDBNull(5) ? null : (int)reader.GetInt16(5);
        }
        if (!paused) nextRunAt = CronSchedule.Next(nextRunAt, utcNow, interval, localTime, weekdays, _zone);
        await using (var command = new NpgsqlCommand("""
            UPDATE cron_jobs SET paused_at=CASE WHEN @paused THEN clock_timestamp() END, pending_due_at=NULL,
                next_run_at=@next_run_at, updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("paused", paused);
            command.Parameters.AddWithValue("next_run_at", NpgsqlDbType.TimestampTz, nextRunAt);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return CronMutationStatus.Succeeded;
    }

    /// <summary>Makes one occurrence due now, beside the cadence (next_run_at is untouched): the scheduler admits it as
    /// it admits a missed occurrence. Refused while a run is queued or running, once a one-shot's occurrence was
    /// admitted (Active), and while the job's provider cannot serve it (Unavailable: it would wait unseen).</summary>
    internal async Task<CronMutationStatus> RunNowAsync(Guid ownerUserId, Guid jobId, DateTime utcNow, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockScheduleAsync(connection, transaction, ownerDb.OwnerUserId, cancellationToken);
        if (await IsHeartbeatAsync(connection, ownerUserId, jobId, cancellationToken)) return CronMutationStatus.Heartbeat;
        await using (var command = new NpgsqlCommand($$"""
            SELECT j.one_shot_run_id IS NOT NULL
                   OR EXISTS (SELECT 1 FROM cron_job_runs cr INNER JOIN runs r ON r.id=cr.run_id
                       WHERE cr.cron_job_id=j.id AND r.status IN ('queued','running')),
                   p.enabled AND {{ProviderUsage.ServesConversationsSql("p")}}, j.paused_at IS NOT NULL
            FROM cron_jobs j
            INNER JOIN conversations c ON c.id=j.conversation_id AND c.owner_user_id=j.owner_user_id
            INNER JOIN providers p ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE j.id=@id AND j.owner_user_id=@owner
            FOR UPDATE OF j;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return CronMutationStatus.NotFound;
            if (reader.GetBoolean(0)) return CronMutationStatus.Active;
            if (reader.GetBoolean(2)) return CronMutationStatus.Paused;
            if (!reader.GetBoolean(1)) return CronMutationStatus.Unavailable;
        }
        await using (var command = new NpgsqlCommand(
            "UPDATE cron_jobs SET pending_due_at=COALESCE(pending_due_at, @now) WHERE id=@id AND owner_user_id=@owner",
            connection, transaction))
        {
            command.Parameters.AddWithValue("id", jobId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return CronMutationStatus.Succeeded;
    }

    // Alias j is a cron job.
    internal static readonly string FinishedOneShotSql = $$"""
        j.one_shot_run_id IS NOT NULL AND EXISTS (
                    SELECT 1 FROM runs terminal_run
                    WHERE terminal_run.id=j.one_shot_run_id
                      AND terminal_run.status IN ('succeeded','failed','cancelled'))
                   AND NOT EXISTS (
                       SELECT 1 FROM cron_job_runs continuation
                       INNER JOIN runs active_run ON active_run.id=continuation.run_id
                       WHERE continuation.cron_job_id=j.id
                         AND active_run.status IN ('queued','running'))
                   AND NOT EXISTS (
                       SELECT 1 FROM pending_user_questions question
                       WHERE question.conversation_id=j.conversation_id
                         AND question.owner_user_id=j.owner_user_id)
                   AND NOT EXISTS (
                       SELECT 1 FROM exec_jobs execution
                       WHERE execution.conversation_id=j.conversation_id
                         AND execution.owner_user_id=j.owner_user_id
                         AND (execution.status IN ('queued','running')
                             OR (execution.started_at IS NOT NULL AND execution.process_settled_at IS NULL)))
                   AND NOT {{SubagentStore.UnfinishedBelowSql("j.conversation_id", reports: true)}}
                   AND NOT EXISTS (
                       SELECT 1 FROM conversation_wakes wake
                       WHERE wake.conversation_id=j.conversation_id
                         AND wake.owner_user_id=j.owner_user_id
                         AND wake.delivered_at IS NULL
                         AND {{ConversationWakeStore.HoldsOneShotHistorySql}})
                   -- Its results reach their origin first: every ended run's delivery is decided (CronDelivery), and a
                   -- channel message it queued has left the outbox (the message goes with the run it names).
                   AND NOT ({{CronDelivery.DeliversSql("j")}} AND EXISTS (
                       SELECT 1 FROM cron_job_runs undelivered WHERE undelivered.cron_job_id=j.id AND undelivered.delivery IS NULL))
                   AND NOT EXISTS (
                       SELECT 1 FROM cron_job_runs sent JOIN channel_outbox message ON message.source_cron_run_id=sent.run_id
                       WHERE sent.cron_job_id=j.id AND message.status IN ('queued','sending'))
        """;

    // Whether a due occurrence of job j can be admitted now, but for its run queue: the provider serves conversations, no due
    // wake and no pending files-and-conversation rewind go first, and no run of the job is queued or running. A held heartbeat
    // waits for its next look (HeartbeatAdmission).
    internal static readonly string AdmissibleSql = $$"""
        p.enabled AND {{ProviderUsage.ServesConversationsSql("p")}}
                   AND j.one_shot_run_id IS NULL AND j.paused_at IS NULL
                   AND (j.pending_due_at IS NOT NULL OR j.next_run_at <= @now)
                   AND (j.held_until IS NULL OR j.held_until <= @now)
                   AND NOT EXISTS (
                       SELECT 1 FROM conversation_wakes wake
                       WHERE wake.conversation_id=j.conversation_id
                         AND wake.owner_user_id=j.owner_user_id
                         AND wake.delivered_at IS NULL
                         AND wake.wake_at <= @now
                         AND {{ConversationWakeStore.AutonomousWakeSql}})
                   AND NOT {{CodingStore.PendingRewindSql("j.conversation_id")}}
                   AND NOT EXISTS (
                       SELECT 1
                       FROM cron_job_runs cr
                       INNER JOIN runs r ON r.id=cr.run_id
                       WHERE cr.cron_job_id=j.id
                         AND r.status IN ('queued','running'))
        """;

    /// <summary>One change of the owner's schedule. A due heartbeat is looked at only when <paramref name="heartbeats"/>
    /// names it, with whether its provider had room for it (HeartbeatAdmission asks before this holds any lock).</summary>
    internal async Task<CronSchedulerAction> ProcessOneAsync(
        Guid scheduleOwner,
        DateTime utcNow,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, bool>? heartbeats = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, scheduleOwner, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockScheduleAsync(connection, transaction, ownerDb.OwnerUserId, cancellationToken);
        // The sweep's owners are a snapshot; this action is not.
        if (!await AccountDirectory.HoldActiveAsync(connection, transaction, scheduleOwner, cancellationToken)) return new(false);
        await using var candidate = new NpgsqlCommand($$"""
            SELECT j.id, j.owner_user_id, j.agent_id, j.conversation_id,
                   j.prompt, j.interval_seconds, j.max_run_duration_seconds,
                   j.isolated, j.one_shot, j.one_shot_run_id,
                   j.next_run_at, j.pending_due_at, j.local_time, j.weekdays, j.paused_at IS NOT NULL,
                   CASE WHEN j.delivery_binding_id IS NOT NULL THEN 2 WHEN j.deliver_to_origin AND j.origin_conversation_id IS NOT NULL THEN 1 ELSE 0 END,
                   j.kind='heartbeat', j.active_from, j.active_until, j.active_days, c.provider_id
            FROM cron_jobs j
            INNER JOIN conversations c
                ON c.id=j.conversation_id AND c.owner_user_id=j.owner_user_id
            INNER JOIN providers p
                ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE j.owner_user_id=@owner AND (EXISTS (
                    SELECT 1
                    FROM cron_job_runs cr
                    INNER JOIN runs r ON r.id=cr.run_id
                    WHERE cr.cron_job_id=j.id
                      AND r.status IN ('queued','running')
                      AND ((NOT j.one_shot AND j.paused_at IS NULL AND j.next_run_at <= @now)
                           OR (r.status='running' AND r.started_at IS NOT NULL
                               AND cr.timed_out_at IS NULL
                               AND r.started_at
                                   + make_interval(secs => j.max_run_duration_seconds)
                                   <= @now)))
               OR ((j.kind='job' OR j.id=ANY(@heartbeats)) AND {{AdmissibleSql}}))
            ORDER BY j.next_run_at, j.created_at, j.id
            FOR UPDATE OF j SKIP LOCKED
            LIMIT 1;
            """, connection, transaction);
        candidate.Parameters.AddWithValue("owner", scheduleOwner);
        candidate.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
        candidate.Parameters.AddWithValue("heartbeats", heartbeats?.Keys.ToArray() ?? []);
        Guid jobId;
        Guid ownerUserId;
        Guid agentId;
        Guid conversationId;
        string prompt;
        int intervalSeconds;
        int maxRunDurationSeconds;
        bool isolated;
        bool oneShot;
        Guid? oneShotRunId;
        DateTime nextRunAt;
        DateTime? pendingDueAt;
        TimeOnly? localTime;
        int? weekdays;
        bool paused;
        bool heartbeat;
        ActiveHours? hours;
        Guid providerId;
        await using (var reader = await candidate.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return new(false);
            jobId = reader.GetGuid(0);
            ownerUserId = reader.GetGuid(1);
            agentId = reader.GetGuid(2);
            conversationId = reader.GetGuid(3);
            prompt = reader.GetString(4);
            intervalSeconds = reader.GetInt32(5);
            maxRunDurationSeconds = reader.GetInt32(6);
            isolated = reader.GetBoolean(7);
            oneShot = reader.GetBoolean(8);
            oneShotRunId = reader.IsDBNull(9) ? null : reader.GetGuid(9);
            nextRunAt = reader.GetDateTime(10);
            pendingDueAt = reader.IsDBNull(11) ? null : reader.GetDateTime(11);
            localTime = reader.IsDBNull(12) ? null : TimeOnly.FromTimeSpan(reader.GetTimeSpan(12));
            weekdays = reader.IsDBNull(13) ? null : (int)reader.GetInt16(13);
            paused = reader.GetBoolean(14);
            // The run is told where its reply goes and how to say nothing.
            heartbeat = reader.GetBoolean(16);
            if (!heartbeat) prompt += reader.GetInt32(15) switch { 2 => CronDelivery.ChannelRunNote, 1 => CronDelivery.RunNote, _ => "" };
            hours = ReadHours(reader, 17);
            providerId = reader.GetGuid(20);
        }
        DateTime Next(DateTime due) => heartbeat ? CronSchedule.NextBeat(due, utcNow, intervalSeconds, hours, _zone)
            : CronSchedule.Next(due, utcNow, intervalSeconds, localTime, weekdays, _zone);

        Guid? activeRunId = null;
        string? activeStatus = null;
        DateTime? activeStartedAt = null;
        await using (var command = new NpgsqlCommand("""
            SELECT r.id, r.status, r.started_at
            FROM cron_job_runs cr
            INNER JOIN runs r ON r.id=cr.run_id
            WHERE cr.cron_job_id=@id AND r.status IN ('queued','running')
            ORDER BY cr.created_at DESC, cr.run_id DESC
            LIMIT 1
            FOR UPDATE OF r;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", jobId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                activeRunId = reader.GetGuid(0);
                activeStatus = reader.GetString(1);
                activeStartedAt = reader.IsDBNull(2) ? null : reader.GetDateTime(2);
            }
        }

        if (activeRunId is not null)
        {
            // A paused job only has its running occurrence's deadline watched.
            if (!oneShot && !paused && nextRunAt <= utcNow)
            {
                // A beat that comes due while the last one still looks is not made up afterwards.
                if (!heartbeat) pendingDueAt ??= nextRunAt;
                nextRunAt = Next(nextRunAt);
            }

            var timedOut = activeStatus == "running" && activeStartedAt is not null
                && activeStartedAt.Value.AddSeconds(maxRunDurationSeconds) <= utcNow;
            await using (var command = new NpgsqlCommand("""
                UPDATE cron_jobs
                SET pending_due_at=@pending_due_at,
                    next_run_at=@next_run_at
                WHERE id=@id;
                """, connection, transaction))
            {
                command.Parameters.AddWithValue("id", jobId);
                command.Parameters.Add("pending_due_at", NpgsqlDbType.TimestampTz).Value =
                    (object?)pendingDueAt ?? DBNull.Value;
                command.Parameters.AddWithValue(
                    "next_run_at", NpgsqlDbType.TimestampTz, nextRunAt);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            if (timedOut)
                await CancelTimedOutRunAsync(
                    connection, transaction, activeRunId.Value, ownerUserId,
                    conversationId, utcNow, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new(true, CancelledRunId: timedOut ? activeRunId : null,
                OwnerUserId: ownerUserId, ConversationId: conversationId);
        }

        if (oneShotRunId is not null || paused)
        {
            // The run may have become terminal after candidate selection. The
            // independent retirement owner handles it; never queue a second
            // occurrence or await browser cleanup in this deadline worker.
            await transaction.CommitAsync(cancellationToken);
            return new(false);
        }

        // Held, not failed, while the provider is disabled or no longer for conversations (its Use for).
        await using (var command = new NpgsqlCommand($"""
            SELECT p.enabled AND {ProviderUsage.ServesConversationsSql("p")}
            FROM conversations c
            INNER JOIN providers p
                ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE c.id=@conversation_id AND c.owner_user_id=@owner_user_id
            FOR UPDATE OF c
            FOR SHARE OF p;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", ownerUserId);
            if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            {
                await transaction.CommitAsync(cancellationToken);
                return new(false);
            }
        }

        // Due wakes keep priority; a pending files-and-conversation rewind holds the occurrence
        // like every autonomous turn (it would continue a timeline whose files were restored).
        await using (var command = new NpgsqlCommand($$"""
            SELECT EXISTS (
                SELECT 1
                FROM conversation_wakes wake
                WHERE wake.conversation_id=@conversation_id
                  AND wake.owner_user_id=@owner_user_id
                  AND wake.delivered_at IS NULL
                  AND wake.wake_at <= @now
                  AND {{ConversationWakeStore.AutonomousWakeSql}})
                OR {{CodingStore.PendingRewindSql("@conversation_id")}};
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation_id", conversationId);
            command.Parameters.AddWithValue("owner_user_id", ownerUserId);
            command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
            {
                await transaction.CommitAsync(cancellationToken);
                return new(false);
            }
        }

        var scheduledFor = pendingDueAt ?? nextRunAt;
        if (heartbeat)
        {
            // Selected for a run that has ended since: the next sweep asks its provider first.
            if (heartbeats?.TryGetValue(jobId, out var room) != true) return new(false);
            if (await HeartbeatStore.PauseIfFailingAsync(ownerDb, jobId, cancellationToken))
            {
                await transaction.CommitAsync(cancellationToken);
                return new(true);
            }
            var active = CronSchedule.FirstActive(utcNow, hours, _zone);
            var hold = active <= utcNow && !(room && await HeartbeatStore.QueueIsFreeAsync(ownerDb, providerId, cancellationToken));
            if (active > utcNow || hold)
            {
                // Outside its active hours (after a downtime, or held until they ended) a beat is dropped; without room at its
                // provider it waits, and the beats that come due meanwhile are this one.
                await HeartbeatStore.PostponeAsync(ownerDb, jobId, hold ? scheduledFor : null,
                    nextRunAt > utcNow ? nextRunAt : hold ? Next(nextRunAt) : active,
                    hold ? utcNow + BackgroundProviderLoadGate.RecheckDelay : null, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new(true);
            }
            prompt = AgentHeartbeat.RunPrompt(prompt, await HeartbeatStore.LastReportAsync(ownerDb, jobId, cancellationToken));
        }
        if (nextRunAt <= utcNow) nextRunAt = Next(nextRunAt);
        var runId = await AdmitAsync(ownerDb, new(jobId, agentId, conversationId, prompt, isolated, oneShot, scheduledFor, nextRunAt), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(true, QueuedRunId: runId, OwnerUserId: ownerUserId,
            ConversationId: conversationId);
    }

    internal sealed record Occurrence(Guid JobId, Guid AgentId, Guid ConversationId, string Prompt, bool Isolated, bool OneShot,
        DateTime ScheduledFor, DateTime NextRunAt);

    // Queues one occurrence of a job the caller has locked and found free, and clears what was pending.
    internal static async Task<Guid> AdmitAsync(OwnerTransaction ownerDb, Occurrence occurrence, CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid();
        await using var command = new NpgsqlCommand("""
            UPDATE cron_jobs
            SET pending_due_at=NULL,
                held_until=NULL,
                next_run_at=@next_run_at,
                one_shot_run_id=CASE WHEN @one_shot THEN @run_id ELSE NULL END
            WHERE id=@job_id;

            INSERT INTO execution_scopes(id,owner_user_id,conversation_id,kind,root_run_id)
            SELECT @run_id,@owner_user_id,@conversation_id,'isolated',@run_id WHERE @isolated;

            INSERT INTO runs (
                id, owner_user_id, conversation_id, request_id, execution_scope_id, status)
            VALUES (
                @run_id, @owner_user_id, @conversation_id, @request_id,
                CASE WHEN @isolated THEN @run_id ELSE (SELECT id FROM execution_scopes
                    WHERE conversation_id=@conversation_id AND kind='ordinary') END, 'queued');

            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id, run_sequence, role, content)
            VALUES (
                @message_id, @owner_user_id, @conversation_id, @run_id, 0,
                'user', @prompt);

            INSERT INTO cron_job_runs (
                cron_job_id, run_id, owner_user_id, agent_id, conversation_id,
                scheduled_for)
            VALUES (
                @job_id, @run_id, @owner_user_id, @agent_id, @conversation_id,
                @scheduled_for);
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("job_id", occurrence.JobId);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("message_id", Guid.NewGuid());
        command.Parameters.AddWithValue("owner_user_id", ownerDb.OwnerUserId);
        command.Parameters.AddWithValue("agent_id", occurrence.AgentId);
        command.Parameters.AddWithValue("conversation_id", occurrence.ConversationId);
        command.Parameters.AddWithValue("isolated", occurrence.Isolated);
        command.Parameters.AddWithValue("one_shot", occurrence.OneShot);
        command.Parameters.AddWithValue("request_id", $"cron:{Guid.NewGuid():N}");
        command.Parameters.AddWithValue("prompt", occurrence.Prompt);
        command.Parameters.AddWithValue("scheduled_for", NpgsqlDbType.TimestampTz, occurrence.ScheduledFor);
        command.Parameters.AddWithValue("next_run_at", NpgsqlDbType.TimestampTz, occurrence.NextRunAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return runId;
    }

    // The runs still going past a recorded deadline: a stopped one until it has settled, and one that was never told, because
    // the commit that recorded it was not confirmed.
    internal async Task<IReadOnlyList<(Guid Run, Guid Conversation)>> TimedOutActiveRunsAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT r.id, r.conversation_id FROM runs r JOIN cron_job_runs cr ON cr.run_id=r.id
            WHERE r.owner_user_id=@owner AND r.status='running' AND cr.timed_out_at IS NOT NULL;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        var runs = new List<(Guid Run, Guid Conversation)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) runs.Add((reader.GetGuid(0), reader.GetGuid(1)));
        return runs;
    }

    // The next due time of each active owner with a job, the one statement an idle pass costs per such owner. ProcessOneAsync
    // can act only on an owner whose time has come or with an occurrence pending; the rest are not visited.
    internal async Task<OwnerSchedule> ReadScheduleAsync(
        DateTime utcNow,
        TimeSpan maximumDelay,
        CancellationToken cancellationToken)
    {
        var due = new List<Guid>();
        DateTime? earliest = null;
        foreach (var ownerUserId in await AccountDirectory.OwnersWithCronJobsAsync(_connectionString, active: true, cancellationToken))
        {
            var (next, pending) = await ReadOwnerScheduleAsync(ownerUserId, utcNow, cancellationToken);
            if (next is not null && (earliest is null || next < earliest)) earliest = next;
            if (pending || next <= utcNow) due.Add(ownerUserId);
        }
        return new(due, OwnerSchedule.DelayUntil(earliest, utcNow, maximumDelay));
    }

    // Each owner's next due time and pending flag. Every idle pass reads it for every active owner, and planning it (about
    // 14 ms) costs more than running it (0.5-6 ms for 0-500 jobs), so it runs prepared, on its generic plan.
    private static readonly string OwnerScheduleSql = $$"""
        SELECT (SELECT MIN(wake_at)
        FROM (
            -- A held heartbeat is not looked at before held_until, so its next beat does not wake the scheduler sooner.
            SELECT GREATEST(j.next_run_at, j.held_until) AS wake_at
            FROM cron_jobs j
            INNER JOIN conversations c
                ON c.id=j.conversation_id AND c.owner_user_id=j.owner_user_id
            INNER JOIN providers p
                ON p.id=c.provider_id AND (p.owner_user_id IS NULL OR p.owner_user_id=c.owner_user_id)
            WHERE j.owner_user_id=@owner AND ((p.enabled AND {{ProviderUsage.ServesConversationsSql("p")}} AND j.one_shot_run_id IS NULL
                   AND j.paused_at IS NULL
                   AND NOT EXISTS (
                       SELECT 1 FROM conversation_wakes wake
                       WHERE wake.conversation_id=j.conversation_id
                         AND wake.owner_user_id=j.owner_user_id
                         AND wake.delivered_at IS NULL
                         AND wake.wake_at <= @now
                         AND {{ConversationWakeStore.AutonomousWakeSql}})
                   -- Held exactly as ProcessOneAsync holds it; reporting the held
                   -- occurrence as due would make the scheduler loop without waiting.
                   AND NOT {{CodingStore.PendingRewindSql("j.conversation_id")}})
               OR (NOT j.one_shot AND j.paused_at IS NULL AND EXISTS (
                SELECT 1
                FROM cron_job_runs cr
                INNER JOIN runs r ON r.id=cr.run_id
                WHERE cr.cron_job_id=j.id
                  AND r.status IN ('queued','running'))))
            UNION ALL
            SELECT r.started_at
                + make_interval(secs => j.max_run_duration_seconds) AS wake_at
            FROM cron_jobs j
            INNER JOIN cron_job_runs cr ON cr.cron_job_id=j.id
            INNER JOIN runs r ON r.id=cr.run_id
            WHERE j.owner_user_id=@owner AND r.status='running' AND r.started_at IS NOT NULL
              AND cr.timed_out_at IS NULL
            UNION ALL
            -- A held heartbeat's next look at its provider; it is not pending before that.
            SELECT j.held_until AS wake_at
            FROM cron_jobs j
            WHERE j.owner_user_id=@owner AND j.held_until > @now AND j.paused_at IS NULL
        ) wake_times),
        EXISTS (SELECT 1 FROM cron_jobs j
            WHERE j.owner_user_id=@owner AND j.pending_due_at IS NOT NULL AND j.one_shot_run_id IS NULL AND j.paused_at IS NULL
              AND (j.held_until IS NULL OR j.held_until <= @now));
        """;

    private async Task<(DateTime? Next, bool Pending)> ReadOwnerScheduleAsync(Guid ownerUserId, DateTime utcNow, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.GenericPlanScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(OwnerScheduleSql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
        await command.PrepareAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.IsDBNull(0) ? null : reader.GetDateTime(0), reader.GetBoolean(1));
    }

    internal Task LockScheduleForMutationAsync(OwnerTransaction ownerDb, CancellationToken cancellationToken) =>
        LockScheduleAsync(ownerDb.Connection, ownerDb.Transaction, ownerDb.OwnerUserId, cancellationToken);

    internal async Task<CronJobRecord?> GetAsync(
        Guid ownerUserId,
        Guid jobId,
        CancellationToken cancellationToken)
    {
        var sql = $$"""
            {{JobSelectSql}}
            WHERE j.id=@id AND j.owner_user_id=@owner_user_id;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    private static CronJobRecord ReadJob(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
        reader.GetInt32(4), reader.GetInt32(5), reader.GetBoolean(6), reader.GetBoolean(7),
        reader.GetDateTime(8), reader.GetBoolean(9), reader.GetInt64(10),
        reader.GetDateTime(11), reader.GetDateTime(12), reader.GetGuid(13),
        reader.GetString(14), reader.GetString(15),
        reader.IsDBNull(16) ? null : reader.GetString(16),
        reader.IsDBNull(17) ? null : new CronRunRecord(
            reader.GetGuid(17), reader.GetString(18), reader.GetDateTime(19),
            reader.IsDBNull(20) ? null : reader.GetDateTime(20),
            reader.IsDBNull(21) ? null : reader.GetDateTime(21),
            reader.IsDBNull(22) ? null : reader.GetString(22), reader.GetDateTime(23),
            reader.IsDBNull(24) ? null : reader.GetDateTime(24),
            reader.IsDBNull(25) ? null : reader.GetDateTime(25),
            reader.IsDBNull(37) ? null : reader.GetString(37),
            reader.IsDBNull(38) ? null : reader.GetString(38),
            reader.IsDBNull(39) ? null : reader.GetDateTime(39)),
        reader.IsDBNull(26) ? null : reader.GetGuid(26),
        reader.GetGuid(27), reader.GetBoolean(28) ? "provider" : null, reader.GetBoolean(29),
        reader.IsDBNull(30) ? null : reader.GetDateTime(30),
        reader.IsDBNull(31) ? null : TimeOnly.FromTimeSpan(reader.GetTimeSpan(31)),
        reader.IsDBNull(32) ? null : (int)reader.GetInt16(32),
        reader.GetBoolean(33),
        reader.IsDBNull(34) ? null : new CronOrigin(reader.GetString(34), reader.IsDBNull(35) ? null : reader.GetString(35), reader.GetBoolean(36)),
        reader.IsDBNull(40) ? null : new CronDeliveryBinding(reader.GetGuid(40), reader.GetString(41),
            ChannelBindingNames.Visible(reader.IsDBNull(42) ? null : reader.GetString(42)), reader.GetBoolean(43),
            reader.IsDBNull(44) ? null : reader.GetString(44)),
        reader.GetBoolean(45) ? new CronHeartbeat(ReadHours(reader, 46), reader.IsDBNull(49) ? null : reader.GetDateTime(49),
            reader.IsDBNull(50) ? null : reader.GetString(50), reader.IsDBNull(51) ? null : reader.GetGuid(51)) : null);

    // active_from, active_until and active_days from the given column on; null when a heartbeat may run at any time.
    internal static ActiveHours? ReadHours(NpgsqlDataReader reader, int column) =>
        reader.IsDBNull(column) && reader.IsDBNull(column + 2) ? null : new(
            reader.IsDBNull(column) ? null : TimeOnly.FromTimeSpan(reader.GetTimeSpan(column)),
            reader.IsDBNull(column + 1) ? null : TimeOnly.FromTimeSpan(reader.GetTimeSpan(column + 1)),
            reader.IsDBNull(column + 2) ? null : (int)reader.GetInt16(column + 2));

    // A job's kind never changes.
    private static async Task<bool> IsHeartbeatAsync(NpgsqlConnection connection, Guid ownerUserId, Guid jobId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT 1 FROM cron_jobs WHERE id=@id AND owner_user_id=@owner AND kind='heartbeat'", connection);
        command.Parameters.AddWithValue("id", jobId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>The agent's heartbeat with its latest run, or null while it has none.</summary>
    internal async Task<CronJobRecord?> GetHeartbeatAsync(Guid ownerUserId, Guid agentId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            {JobSelectSql}
            WHERE j.agent_id=@agent AND j.owner_user_id=@owner AND j.kind='heartbeat';
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    internal const string CronVoiceBindingError = "A voice channel cannot take scheduled results: they are never spoken. Choose a text channel.";

    // Why this job cannot have the chosen binding as its destination, or null: it must be the owner's (the key), belong to
    // the job's agent, and be a text channel that can take a message now. The binding is share-locked for the rest of the
    // transaction, so it cannot be moved to another agent or mode between this check and the job's write.
    internal static async Task<CronMutationResult?> DeliveryBindingErrorAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid agentId, Guid bindingId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT b.agent_id=@agent, b.channel_mode='voice', {CronDelivery.BindingUnavailableSql("b", "route", "@agent")}
            FROM channel_bindings b
            LEFT JOIN channel_routes route ON route.binding_id=b.id AND route.owner_user_id=b.owner_user_id
            WHERE b.id=@binding AND b.owner_user_id=@owner
            FOR SHARE OF b;
            """, connection, transaction);
        command.Parameters.AddWithValue("binding", bindingId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("agent", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return new(CronMutationStatus.Invalid, Error: "The chosen channel binding was not found.", Code: "binding_not_found");
        if (!reader.GetBoolean(0))
            return new(CronMutationStatus.Invalid, Error: "That channel binding belongs to another agent; a job posts only to its own agent's channels.",
                Code: "binding_agent");
        if (reader.GetBoolean(1)) return new(CronMutationStatus.Invalid, Error: CronVoiceBindingError, Code: "voice_binding");
        return reader.IsDBNull(2) ? null : new(CronMutationStatus.Invalid, Error: reader.GetString(2), Code: "binding_unavailable");
    }

    /// <summary>Every binding of this agent with whether a job can post its results to it now and, when not, why (the Cron
    /// view's choices); the offered ones first, each group by name. Null when the agent is not the owner's.</summary>
    internal async Task<IReadOnlyList<CronDeliveryChannel>?> ListDeliveryChannelsAsync(Guid ownerUserId, Guid agentId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner);
            SELECT b.id, b.display_name, b.native_conversation_name, b.native_thread_id IS NOT NULL, b.multi_user AND NOT b.allow_memory_lookups,
                   unavailable
            FROM channel_bindings b
            LEFT JOIN channel_routes route ON route.binding_id=b.id AND route.owner_user_id=b.owner_user_id
            CROSS JOIN LATERAL (SELECT {CronDelivery.BindingUnavailableSql("b", "route", "@agent")} AS unavailable) reason
            WHERE b.owner_user_id=@owner AND b.agent_id=@agent
            ORDER BY unavailable IS NOT NULL, b.display_name, b.id;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("agent", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return null;
        await reader.NextResultAsync(cancellationToken);
        var channels = new List<CronDeliveryChannel>();
        while (await reader.ReadAsync(cancellationToken))
            channels.Add(new(reader.GetGuid(0), reader.GetString(1), ChannelBindingNames.Visible(reader.IsDBNull(2) ? null : reader.GetString(2)),
                reader.GetBoolean(3), reader.GetBoolean(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        return channels;
    }

    internal static async Task LockScheduleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(@namespace, hashtext(@owner::text))", connection, transaction);
        command.Parameters.AddWithValue("namespace", ScheduleLockNamespace);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<bool> LockProviderSnapshotAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        ProviderConfig expected,
        CancellationToken cancellationToken)
    {
        await using (var owner = new NpgsqlCommand(
            "SELECT 1 FROM users WHERE id=@owner_user_id FOR NO KEY UPDATE",
            connection, transaction))
        {
            owner.Parameters.AddWithValue("owner_user_id", ownerUserId);
            if (await owner.ExecuteScalarAsync(cancellationToken) is null) return false;
        }
        await using var command = new NpgsqlCommand("""
            SELECT type, base_url, model, request_timeout_seconds, enabled,
                   configuration::text
            FROM providers
            WHERE id=@id AND (owner_user_id IS NULL OR owner_user_id=@owner_user_id)
            FOR SHARE;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", expected.Id);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return false;
        return reader.GetBoolean(4)
            && string.Equals(reader.GetString(0), expected.Type, StringComparison.Ordinal)
            && string.Equals(reader.IsDBNull(1) ? null : reader.GetString(1),
                expected.BaseUrl?.AbsoluteUri, StringComparison.Ordinal)
            && string.Equals(reader.GetString(2), expected.Model, StringComparison.Ordinal)
            && reader.GetInt32(3) == (int)expected.RequestTimeout.TotalSeconds
            && string.Equals(reader.GetString(5), expected.ConfigurationJson,
                StringComparison.Ordinal);
    }

    private static void AddDefinitionParameters(
        NpgsqlCommand command,
        Guid ownerUserId,
        Guid agentId,
        Guid conversationId,
        CronJobInput input)
    {
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("agent_id", agentId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("provider_id", input.Provider.Id);
        command.Parameters.AddWithValue("model", input.Model);
        command.Parameters.Add("reasoning_effort", NpgsqlDbType.Text).Value =
            (object?)input.ReasoningEffort ?? DBNull.Value;
        command.Parameters.AddWithValue("prompt", input.Prompt);
        command.Parameters.AddWithValue("interval_seconds", input.IntervalSeconds);
        command.Parameters.AddWithValue(
            "max_run_duration_seconds", input.MaxRunDurationSeconds);
        command.Parameters.AddWithValue("isolated", input.Isolated);
        command.Parameters.AddWithValue("one_shot", input.OneShot);
        command.Parameters.Add("local_time", NpgsqlDbType.Time).Value = input.LocalTime is { } time ? time.ToTimeSpan() : DBNull.Value;
        command.Parameters.Add("weekdays", NpgsqlDbType.Smallint).Value = input.Weekdays is { } days ? (short)days : DBNull.Value;
        command.Parameters.AddWithValue("node_set", input.Node.Set);
        command.Parameters.Add("node_id", NpgsqlDbType.Uuid).Value = (object?)input.Node.Id ?? DBNull.Value;
    }

    private static async Task CancelTimedOutRunAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid runId,
        Guid ownerUserId,
        Guid conversationId,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE cron_job_runs
            SET cancellation_requested_at=GREATEST(@now, created_at),
                timed_out_at=GREATEST(@now, created_at)
            WHERE run_id=@run_id AND timed_out_at IS NULL;

            UPDATE tool_executions
            SET status='execution_failed',
                completed_at=GREATEST(clock_timestamp(), COALESCE(started_at, requested_at)),
                error='Scheduled run exceeded its maximum duration.',
                provider_result_content = CASE
                    WHEN provider_turn_id IS NULL THEN provider_result_content
                    ELSE jsonb_build_object(
                        'error', 'Scheduled run exceeded its maximum duration.')::text
                END
            WHERE run_id=@run_id AND owner_user_id=@owner_user_id
              AND status IN ('pending','running');

            UPDATE execution_scopes
            SET provider_continuation_id=NULL,
                provider_continuation_fingerprint=NULL,
                autonomous_epoch=autonomous_epoch+1
            WHERE id=(SELECT execution_scope_id FROM runs WHERE id=@run_id)
                AND conversation_id=@conversation_id AND owner_user_id=@owner_user_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("run_id", runId);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("conversation_id", conversationId);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
