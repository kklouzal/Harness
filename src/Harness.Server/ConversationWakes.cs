using System.Text;
using Npgsql;
using NpgsqlTypes;

internal sealed class ConversationWakeSignal : CoalescingWakeSignal;

internal sealed record ConversationWakeRecord(
    Guid Id,
    string Kind,
    string Content,
    DateTime WakeAt,
    Guid? ChannelOriginEventId = null,
    Guid? OriginatingRunId = null,
    // Where the parts of Content delivered so far end (LongWakes), in UTF-16 units; null: none was.
    int[]? PartEnds = null,
    // The stored content's UTF-8 size, for a reader that leaves a long content out (PeekDueAsync).
    long? StoredBytes = null);

internal sealed record ConversationWakeCandidate(
    Guid OwnerUserId,
    Guid ConversationId,
    string ProviderType,
    Guid? ActiveRunId,
    string? ActiveRunStatus,
    long? ActiveUserMessageBytes,
    Guid? ChannelOriginEventId,
    IReadOnlyList<ConversationWakeRecord> Wakes,
    Guid ExecutionScopeId,
    // The active run's snapshot, otherwise the conversation's provider now, as ProviderType.
    ProviderUseFor ProviderUseFor = ProviderUsage.Unset,
    Guid? VoiceOriginRunId = null);

internal sealed record ConversationWakeQueuedRun(
    Guid RunId,
    Guid OwnerUserId,
    Guid ConversationId);

/// <param name="Count">How many events (or parts) Content holds; 0 when every due event was withheld.</param>
/// <param name="TookLong">Whether a long event is among them (LongWakes).</param>
internal sealed record ConversationWakeBoundaryDelivery(
    string Content,
    int Count,
    IReadOnlyList<WithheldWake> Withheld,
    bool TookLong = false);

internal sealed class ConversationWakeStore(
    IConfiguration configuration,
    ConversationWakeSignal wakeSignal,
    IPendingConversationRewindSource? pendingRewinds = null,
    SubagentWakeSignal? subagentWake = null)
{
    internal const int MaximumBatchSize = 16;
    internal const int MaximumContentCharacters = 2_000;
    // Every kind there is: conversation_wakes_kind_check (SubagentSchema).
    internal const string KindsSql =
        "'exec_job','timer','runtime','subagent','agent_message','team_wait','team_notice','ledger','goal'";
    // A subagent's report is stored whole: its last reply (at most MaxAssistantContentBytes) with its heading and error.
    internal const int MaximumSubagentContentCharacters = 4_194_304;
    internal const int MaximumMessageBytes = 1_048_576;
    // A longer content is not read by the scheduler's scan (PeekDueAsync), only by its delivery.
    private const int ShownWakeBytes = 16_000;
    internal static readonly TimeSpan ExecCompletionGracePeriod = TimeSpan.FromSeconds(1);
    // Requires the query's wake alias. Runtime recovery uses the interrupted
    // run ID as its source; lifecycle notices use independent event identities.
    // Housekeeping stays durable for boundary delivery, not autonomous work.
    // Source authority survives completion and late job notification creation. A
    // stop advances the scope epoch; a later user turn cannot revive old wakes.
    // What the subagents of a conversation send it stands longer: a person's Stop ends that conversation's own work
    // only (ConversationStop, team_epoch).
    // Independent runtime housekeeping has no source run and remains passive.
    internal const string UnsuppressedWakeSql = """
        EXISTS (
            SELECT 1 FROM execution_scopes wake_scope
            WHERE wake_scope.id=wake.execution_scope_id
              AND wake_scope.owner_user_id=wake.owner_user_id
              AND wake_scope.conversation_id=wake.conversation_id
              AND wake_scope.kind <> 'legacy_unknown'
              AND (EXISTS (
                  SELECT 1 FROM runs wake_origin
                  WHERE wake_origin.execution_scope_id=wake_scope.id
                    AND wake_origin.autonomous_epoch >= CASE WHEN wake.kind IN ('subagent','team_notice')
                        THEN COALESCE(wake_scope.team_epoch,wake_scope.autonomous_epoch) ELSE wake_scope.autonomous_epoch END
                    AND wake_origin.id = CASE wake.kind
                        WHEN 'timer' THEN (SELECT run_id FROM tool_executions WHERE id=wake.source_id)
                        WHEN 'exec_job' THEN (SELECT job.originating_run_id FROM exec_jobs job
                            WHERE job.id=wake.source_id AND job.owner_user_id=wake.owner_user_id
                              AND job.conversation_id=wake.conversation_id)
                        WHEN 'runtime' THEN wake.source_id
                        WHEN 'subagent' THEN (SELECT task.parent_run_id FROM subagent_tasks task
                            WHERE task.id=wake.source_id AND task.owner_user_id=wake.owner_user_id
                              AND task.parent_conversation_id=wake.conversation_id
                              AND task.parent_execution_scope_id=wake.execution_scope_id)
                        WHEN 'team_wait' THEN (SELECT run_id FROM tool_executions WHERE id=wake.source_id)
                        WHEN 'team_notice' THEN (SELECT authority_run_id FROM team_notices WHERE id=wake.source_id)
                        WHEN 'ledger' THEN wake.source_id
                        WHEN 'goal' THEN wake.source_id
                    END
                    -- Sent when that run ended with work left (ConversationGoals.FinishTurnAsync); whatever runs next replaces it,
                    -- and Clear context ends the ledger it is about. A scheduled job's notice (CronDelivery) is no turn.
                    AND (wake.kind NOT IN ('ledger','goal') OR ((wake_scope.context_reset_at >= wake.created_at) IS NOT TRUE
                        AND NOT EXISTS (SELECT 1 FROM runs later
                            WHERE later.conversation_id=wake.conversation_id AND later.owner_user_id=wake.owner_user_id
                              AND later.created_at > wake_origin.created_at
                              AND (later.request_id LIKE '
        """ + CronDelivery.NoticeRequestPrefix + """
        %') IS NOT TRUE)))
                    AND (wake.kind <> 'goal' OR
        """ + "\n" + ConversationGoals.EventStandsSql + """
                    )
                    -- A member's job notice stands while the activation that started the job does; true for any other
                    -- conversation's run.
                    AND (wake.kind <> 'exec_job' OR harness_activation_live(wake_origin.id)))
                  OR (wake.kind='runtime' AND wake_scope.kind='ordinary'
                      AND NOT EXISTS (SELECT 1 FROM runs WHERE id=wake.source_id))
                  -- An agent message stands while the team of the parent-side run that authorized it does: what ends that
                  -- team revokes undelivered messages in both directions. Below the first level that run is itself an
                  -- activation, which stands while the runs above it do.
                  OR (wake.kind='agent_message' AND EXISTS (
                      SELECT 1 FROM team_message_deliveries wake_delivery
                      JOIN runs wake_authority ON wake_authority.id=wake_delivery.authority_run_id
                      JOIN execution_scopes wake_authority_scope ON wake_authority_scope.id=wake_authority.execution_scope_id
                      WHERE wake_delivery.id=wake.source_id
                        AND wake_authority.autonomous_epoch >= COALESCE(wake_authority_scope.team_epoch,wake_authority_scope.autonomous_epoch)
                        AND harness_activation_live(wake_authority.id))))
              -- Likewise a report to a member (a nested parent).
              AND (wake.kind <> 'subagent' OR harness_activation_live((SELECT report_task.parent_run_id FROM subagent_tasks report_task
                  WHERE report_task.id=wake.source_id))))
        AND NOT EXISTS (
            SELECT 1 FROM runs voice_origin WHERE voice_origin.id=
        """ + EsphomeVoiceLineage.WakeOriginSql + """

              AND ((voice_origin.status='cancelled' AND NOT voice_origin.team_goes_on) OR NOT harness_esphome_voice_current(voice_origin.owner_user_id,
                  voice_origin.esphome_voice_device_id, voice_origin.esphome_voice_revision)))
        """;
    // A wake may start or steer a run. An idle subagent member is started only by an addressed message that wakes it, by
    // its own wait's timeout, by its own children's reports or by the completion of its own background job (unless its
    // retirement is under way: the jobs it cancels end silently), and only while its parent has a free active-children
    // slot and its team a free active-members slot (SubagentStore.AdmitActivationAsync rechecks under the team lock).
    // Retired members never hold a slot (SubagentStore.OccupiesSlotSql), so the counts skip them. A pending team.wait(for:
    // all) holds its agent's subagent reports while any child is outstanding, so N children cost the parent one activation; a
    // wait naming members holds them while any named member is outstanding (for: any: holds only the others' reports). A superseded wait's timeout never wakes (team_waits row gone). A Harness notice (team_notices) wakes
    // only when it is a reminder, and is held while its agent waits in team wait: what ends the wait delivers it too. A job that
    // a restart interrupted wakes nobody, unless its command had moved to the background while a call waited for it
    // (ForegroundCommands), as that agent was told that the result arrives by itself, or a goal is active, whose follow-up
    // waited for the job (ConversationGoals.FinishTurnAsync). Nothing starts an agent that a person stopped but a message to it
    // (ConversationStop.HeldWakeSql).
    internal const string AutonomousWakeSql = "(" + UnsuppressedWakeSql + " AND NOT " + ConversationStop.HeldWakeSql + " AND " + """
        (NOT EXISTS (SELECT 1 FROM team_members wake_member
            WHERE wake_member.conversation_id=wake.conversation_id
              AND wake_member.owner_user_id=wake.owner_user_id)
         OR EXISTS (SELECT 1 FROM runs active_child
            WHERE active_child.conversation_id=wake.conversation_id
              AND active_child.owner_user_id=wake.owner_user_id AND active_child.status='running')
         OR (wake.kind IN ('agent_message','team_wait','subagent','team_notice','exec_job') AND EXISTS (SELECT 1 FROM team_members slot_self
            WHERE slot_self.conversation_id=wake.conversation_id AND slot_self.owner_user_id=wake.owner_user_id
              AND slot_self.retired_at IS NULL
              AND (wake.kind <> 'exec_job' OR (slot_self.retire_requested_at IS NULL AND slot_self.retire_deferred_at IS NULL))
              AND (SELECT count(*) FROM team_members slot_member
                  WHERE slot_member.parent_conversation_id=slot_self.parent_conversation_id AND slot_member.owner_user_id=slot_self.owner_user_id
                    AND slot_member.retired_at IS NULL
                    AND EXISTS (SELECT 1 FROM subagent_tasks slot_task JOIN runs slot_run ON slot_run.id=slot_task.id
                        WHERE slot_task.member_id=slot_member.id AND (slot_run.status IN ('queued','running') OR slot_task.settled_at IS NULL)))
                < (SELECT COALESCE(NULLIF(active_children_per_agent,0),2147483647) FROM subagent_settings WHERE singleton)
              AND (SELECT count(*) FROM team_members slot_member
                  WHERE slot_member.team_conversation_id=slot_self.team_conversation_id AND slot_member.owner_user_id=slot_self.owner_user_id
                    AND slot_member.retired_at IS NULL
                    AND EXISTS (SELECT 1 FROM subagent_tasks slot_task JOIN runs slot_run ON slot_run.id=slot_task.id
                        WHERE slot_task.member_id=slot_member.id AND (slot_run.status IN ('queued','running') OR slot_task.settled_at IS NULL)))
                < (SELECT COALESCE(NULLIF(active_members_per_team,0),2147483647) FROM subagent_settings WHERE singleton))))
        -- A long event that the turn it was queued for did not take starts another only when that turn succeeded and took
        -- something: a turn that fails, or never has room, is not repeated. The next part of one waits for the end of the
        -- turn that took the last. Either way the event stays due for any later turn (LongWakes).
        AND (wake.offered_run_id IS NULL OR EXISTS (SELECT 1 FROM runs offered WHERE offered.id=wake.offered_run_id
            AND (offered.status IN ('queued','running') OR (offered.status='succeeded' AND (
                EXISTS (SELECT 1 FROM conversation_wakes offered_with WHERE offered_with.delivered_run_id=offered.id)
                OR EXISTS (SELECT 1 FROM conversation_wakes offered_part WHERE offered_part.part_run_id=offered.id))))))
        AND (wake.part_run_id IS NULL OR NOT EXISTS (SELECT 1 FROM runs part_run
            WHERE part_run.id=wake.part_run_id AND part_run.status='running'))
        AND (wake.kind IN ('timer', 'ledger', 'goal')
         OR (wake.kind = 'subagent' AND NOT EXISTS (
             SELECT 1 FROM team_waits held_wait WHERE held_wait.conversation_id=wake.conversation_id
               AND (held_wait.mode='all' OR (held_wait.members IS NOT NULL AND NOT EXISTS (SELECT 1 FROM subagent_tasks held_source
                   WHERE held_source.id=wake.source_id AND held_source.member_id=ANY(held_wait.members))))
               AND EXISTS (SELECT 1 FROM team_members held_child
                   WHERE held_child.parent_conversation_id=wake.conversation_id AND held_child.retired_at IS NULL
                     AND (held_wait.members IS NULL OR held_child.id=ANY(held_wait.members))
                     AND (EXISTS (SELECT 1 FROM subagent_tasks held_task
                              WHERE held_task.member_id=held_child.id AND held_task.reported_at IS NULL)
                          -- SubagentStore.PendingWakeMessageSql: a message that a Stop holds starts nobody.
                          OR EXISTS (SELECT 1 FROM conversation_wakes wake
                              JOIN team_message_deliveries held_delivery ON held_delivery.id=wake.source_id
                              WHERE wake.conversation_id=held_child.conversation_id
                                AND wake.kind='agent_message' AND wake.delivered_at IS NULL
                                AND held_delivery.wake AND NOT
        """ + " " + ConversationStop.HeldWakeSql + """
                              )
                          OR EXISTS (SELECT 1 FROM team_waits held_grandchildren
                              WHERE held_grandchildren.conversation_id=held_child.conversation_id AND held_grandchildren.on_children)))))
         OR (wake.kind = 'agent_message' AND EXISTS (
             SELECT 1 FROM team_message_deliveries waking WHERE waking.id=wake.source_id AND waking.wake))
         OR (wake.kind = 'team_wait' AND EXISTS (
             SELECT 1 FROM team_waits live_wait WHERE live_wait.tool_execution_id=wake.source_id))
         OR (wake.kind = 'team_notice' AND EXISTS (
             SELECT 1 FROM team_notices waking_notice WHERE waking_notice.id=wake.source_id AND waking_notice.wake)
             AND NOT EXISTS (SELECT 1 FROM team_waits notice_wait WHERE notice_wait.conversation_id=wake.conversation_id))
         OR (wake.kind = 'exec_job' AND NOT EXISTS (
             SELECT 1 FROM exec_jobs wake_job WHERE wake_job.id=wake.source_id
               AND wake_job.status = 'interrupted' AND NOT wake_job.moved
               AND NOT EXISTS (SELECT 1 FROM conversation_goals waiting_goal
                   WHERE waiting_goal.conversation_id=wake.conversation_id AND waiting_goal.status='active')))
         OR (wake.kind = 'runtime' AND EXISTS (
             SELECT 1 FROM runs wake_run WHERE wake_run.id=wake.source_id
               AND wake_run.status='failed'))))
        """;
    // Ambiguous historical work is held for review, whereas a known revoked
    // authority must not prevent normal one-shot cleanup forever.
    internal const string HoldsOneShotHistorySql = "(" + AutonomousWakeSql + """
         OR wake.execution_scope_id IS NULL
         OR EXISTS (SELECT 1 FROM execution_scopes held_scope
                    WHERE held_scope.id=wake.execution_scope_id AND held_scope.kind='legacy_unknown'))
        """;
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException(
            "Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    private readonly IPendingConversationRewindSource _pendingRewinds =
        pendingRewinds ?? NoPendingConversationRewindSource.Instance;

    // A runtime sits in a tenant Pod, so everything it reports is that tenant's own claim. An event only ever
    // wakes a conversation this owner has, under this agent. A wake's source is derived with the owner in it and
    // its id is generated here, so a chosen id can neither collide with another owner's wake nor suppress it.
    // Time comes no later than now. Any account state: a lost handle's notice stays durable for a disabled
    // account, and starts nothing while it is disabled. A repeat is safe (unique source).
    internal async Task EnqueueRuntimeEventsAsync(Guid ownerUserId, IReadOnlyList<RuntimeLifecycleEvent> items, CancellationToken token)
    {
        if (items.Count == 0) return;
        if (items.Count > RuntimeLifecycleJournal.Capacity) throw new ArgumentOutOfRangeException(nameof(items));
        foreach (var item in items) EnsureContent(RuntimeLifecycleJournal.Content(item));
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var item in items)
        {
            var content = RuntimeLifecycleJournal.Content(item);
            var command = new NpgsqlBatchCommand("""
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,channel_origin_event_id)
            SELECT gen_random_uuid(),c.owner_user_id,c.id,'runtime',md5(@identity)::uuid,@content,LEAST(@at,clock_timestamp()),
                (SELECT channel_origin_event_id FROM runs WHERE conversation_id=c.id ORDER BY created_at DESC,id DESC LIMIT 1)
            FROM conversations c WHERE c.id=@conversation AND c.agent_id=@agent AND c.owner_user_id=@owner
            ON CONFLICT (kind,source_id) DO NOTHING;
            """);
            // MD5 is only a deterministic deduplication identity, never authentication.
            command.Parameters.AddWithValue("identity", $"runtime-event:{ownerUserId:D}:{item.Id:D}");
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("conversation", item.ConversationId);
            command.Parameters.AddWithValue("agent", item.AgentId);
            command.Parameters.AddWithValue("content", content);
            command.Parameters.AddWithValue("at", item.OccurredAt.UtcDateTime);
            batch.BatchCommands.Add(command);
        }
        await batch.ExecuteNonQueryAsync(token);
        await transaction.CommitAsync(token);
        wakeSignal.Signal();
    }

    internal async Task EnqueueRuntimeBootAsync(Guid ownerUserId, RuntimeIdentity runtime, long droppedOldest, CancellationToken token)
    {
        // Notify recently used browser conversations, not every historical conversation.
        // Two hours is the maximum supported idle lifetime. A notice does not assert
        // a session was open: it explicitly invalidates any pre-boot live handle.
        var content = $"[Harness execution runtime started]\nStarted at: {runtime.StartedAt:O}\n" +
            $"Instance: {runtime.InstanceId:D}\nEarlier live browser/PTY handles cannot survive this restart. " +
            "Background jobs are not replayed; inspect interrupted jobs before explicitly restarting work.\n" +
            $"Runtime event journal: {droppedOldest} dropped, oldest-first (bounded at {RuntimeLifecycleJournal.Capacity}); " +
            "delivered conversation events are durable.";
        EnsureContent(content);
        var observation = droppedOldest == 0 ? runtime.StartedAt.UtcDateTime : DateTime.UtcNow;
        // Only this owner's conversations; a repeat is safe (deterministic source). The start time is the
        // runtime's own claim, so it can name no time later than now.
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, token))
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,kind,source_id,content,wake_at,channel_origin_event_id)
                SELECT gen_random_uuid(),c.owner_user_id,c.id,'runtime',
                    md5(@identity || ':' || c.id::text)::uuid,@content,LEAST(@at,clock_timestamp()),
                    (SELECT channel_origin_event_id FROM runs WHERE conversation_id=c.id ORDER BY created_at DESC,id DESC LIMIT 1)
                FROM conversations c WHERE c.owner_user_id=@owner AND EXISTS (
                    SELECT 1 FROM tool_executions t WHERE t.conversation_id=c.id
                        AND t.provider_tool_name IN ('playwright_page','playwright_act','playwright_inspect') AND t.started_at >= @since AND t.started_at <= @before)
                ON CONFLICT (kind,source_id) DO NOTHING;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            // MD5 is only a deterministic deduplication identity, never authentication.
            command.Parameters.AddWithValue("identity", $"runtime:{ownerUserId:D}:{runtime.InstanceId:D}:{droppedOldest}");
            command.Parameters.AddWithValue("content", content);
            command.Parameters.AddWithValue("at", runtime.StartedAt.UtcDateTime);
            command.Parameters.AddWithValue("since", observation.AddHours(-2));
            command.Parameters.AddWithValue("before", observation);
            await command.ExecuteNonQueryAsync(token);
        }
        wakeSignal.Signal();
    }

    internal async Task<(Guid WakeId, DateTime WakeAtUtc, string ProviderResult)> ScheduleYieldAsync(
        RunWorker.RunClaim claim,
        Guid toolExecutionId,
        YieldUntilTool.Arguments arguments,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        if (!YieldUntilTool.TryResolveWakeAt(
                arguments, utcNow, out var wakeAtUtc, out var error))
            throw new InvalidOperationException(error);

        var wakeId = Guid.NewGuid();
        var content = YieldUntilTool.WakeContent(wakeId, wakeAtUtc, arguments.Reason);
        EnsureContent(content);
        var providerResult = YieldUntilTool.ProviderResult(wakeId, wakeAtUtc);

        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO conversation_wakes (
                id, owner_user_id, conversation_id, kind, source_id,
                content, wake_at, channel_origin_event_id)
            SELECT @id, r.owner_user_id, r.conversation_id, 'timer', @source_id,
                   @content, @wake_at, r.channel_origin_event_id
            FROM runs r
            INNER JOIN tool_executions execution
                ON execution.id=@source_id
               AND execution.run_id=r.id
               AND execution.owner_user_id=r.owner_user_id
               AND execution.conversation_id=r.conversation_id
            WHERE r.id=@run_id AND r.owner_user_id=@owner_user_id
              AND r.conversation_id=@conversation_id AND r.status='running'
              AND execution.status='running';
            """, connection, transaction))
        {
            AddRunIdentity(insert, claim);
            insert.Parameters.AddWithValue("id", wakeId);
            insert.Parameters.AddWithValue("source_id", toolExecutionId);
            insert.Parameters.AddWithValue("content", content);
            insert.Parameters.AddWithValue("wake_at", NpgsqlDbType.TimestampTz, wakeAtUtc);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException(
                    "yield_until lost its active run or tool execution while scheduling the wake.");
        }

        await using (var complete = new NpgsqlCommand("""
            UPDATE tool_executions
            SET status='succeeded', stdout='', exit_code=0,
                provider_result_content=@provider_result,
                completed_at=GREATEST(clock_timestamp(), started_at)
            WHERE id=@source_id AND run_id=@run_id
              AND owner_user_id=@owner_user_id
              AND conversation_id=@conversation_id AND status='running';
            """, connection, transaction))
        {
            AddRunIdentity(complete, claim);
            complete.Parameters.AddWithValue("source_id", toolExecutionId);
            complete.Parameters.AddWithValue("provider_result", providerResult);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException(
                    "yield_until lost its active tool execution while saving the schedule.");
        }

        await transaction.CommitAsync(cancellationToken);
        wakeSignal.Signal();
        return (wakeId, wakeAtUtc, providerResult);
    }

    // The job's own conversation receives the notice, a subagent member's included: it wakes the member under the usual
    // slot rules (AutonomousWakeSql). A retired member has no unsettled job (its retirement cancels and settles them first).
    internal async Task EnqueueExecCompletionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid jobId,
        Guid ownerUserId,
        Guid conversationId,
        string command,
        string status,
        DateTime completedAt,
        int? exitCode,
        string? error,
        long stdoutBytes,
        long stderrBytes,
        CancellationToken cancellationToken,
        MovedCommandNotice? moved = null)
    {
        var content = ExecCompletionContent(
            jobId, conversationId, command, status, completedAt, exitCode, error,
            stdoutBytes, stderrBytes, moved);
        EnsureContent(content, moved is null ? MaximumContentCharacters : MovedCommandNotice.MaximumContentCharacters);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO conversation_wakes (
                id, owner_user_id, conversation_id, execution_scope_id, kind, source_id,
                content, wake_at, channel_origin_event_id)
            SELECT @id, job.owner_user_id, job.conversation_id, origin.execution_scope_id,
                   'exec_job', job.id, @content, @wake_at, origin.channel_origin_event_id
            FROM exec_jobs job
            JOIN runs origin ON origin.id=job.originating_run_id AND origin.owner_user_id=job.owner_user_id
                AND origin.conversation_id=job.conversation_id
            WHERE job.id=@source_id AND job.owner_user_id=@owner_user_id AND job.conversation_id=@conversation_id
            ON CONFLICT (kind, source_id) DO UPDATE
            SET content=EXCLUDED.content
            WHERE conversation_wakes.delivered_at IS NULL
              AND conversation_wakes.steering_run_id IS NULL;
            """, connection, transaction);
        insert.Parameters.AddWithValue("id", Guid.NewGuid());
        insert.Parameters.AddWithValue("owner_user_id", ownerUserId);
        insert.Parameters.AddWithValue("conversation_id", conversationId);
        insert.Parameters.AddWithValue("source_id", jobId);
        insert.Parameters.AddWithValue("content", content);
        insert.Parameters.AddWithValue(
            "wake_at", NpgsqlDbType.TimestampTz,
            completedAt.Add(ExecCompletionGracePeriod));
        await insert.ExecuteNonQueryAsync(cancellationToken);
    }

    // Called in the transaction that records the child's terminal report. The
    // durable source identity makes recovery/idempotent completion safe.
    internal static async Task EnqueueSubagentCompletionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid taskId,
        string content,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(content) || content.Length > MaximumSubagentContentCharacters)
            throw new InvalidOperationException("Subagent completion exceeded its durable wake bound.");
        await using var command = new NpgsqlCommand("""
            INSERT INTO conversation_wakes(
                id, owner_user_id, conversation_id, execution_scope_id,
                kind, source_id, content, wake_at, channel_origin_event_id)
            SELECT gen_random_uuid(), task.owner_user_id, task.parent_conversation_id,
                   task.parent_execution_scope_id, 'subagent', task.id, @content,
                   clock_timestamp(), parent.channel_origin_event_id
            FROM subagent_tasks task
            JOIN runs parent ON parent.id=task.parent_run_id
                AND parent.owner_user_id=task.owner_user_id
                AND parent.conversation_id=task.parent_conversation_id
                AND parent.execution_scope_id=task.parent_execution_scope_id
            WHERE task.id=@task
            ON CONFLICT (kind, source_id) DO NOTHING;
            SELECT EXISTS (SELECT 1 FROM conversation_wakes
                WHERE kind='subagent' AND source_id=@task);
            """, connection, transaction);
        command.Parameters.AddWithValue("task", taskId);
        command.Parameters.AddWithValue("content", content);
        if (await command.ExecuteScalarAsync(cancellationToken) is not true)
            throw new InvalidOperationException("Subagent completion has no valid parent wake target.");
    }

    // The wake lock order: delivery order (wake_at, created_at, id), which never changes for a row. A statement that may
    // wait on several wakes locks them in it before changing any: turn admission and boundary delivery take their batch
    // in it, route settlement (ChannelRouteLifecycle.RetireWakesSql) and subagent status observation lock theirs in it,
    // and a deletion locks the wakes it cascades to here. A run is locked before its wakes, so a deletion first locks the
    // runs it cascades to, in route settlement's order (created_at, id): settlement's cancellation keeps the lock on a run
    // that finished while its UPDATE waited (the recheck fails, the row stays locked) and then locks fenced wakes, which
    // may be the deleted conversation's.
    // The deleted conversations are the given ones and their subagents' at every depth.
    private const string DeletedConversationsSql = """
        conversation_id IN (
            WITH RECURSIVE deleted(id) AS (
                SELECT unnest(@conversations)
                UNION
                SELECT member.conversation_id FROM deleted JOIN team_members member
                    ON member.owner_user_id=@owner AND member.parent_conversation_id=deleted.id)
            SELECT id FROM deleted)
        """;
    private const string LockConversationRunsAndWakesSql = $"""
        SELECT 1 FROM runs WHERE owner_user_id=@owner AND {DeletedConversationsSql}
        ORDER BY created_at, id FOR UPDATE;
        SELECT 1 FROM conversation_wakes WHERE owner_user_id=@owner AND {DeletedConversationsSql}
        ORDER BY wake_at, created_at, id FOR UPDATE;
        """;

    /// <summary>Before deleting <paramref name="conversations"/> in this transaction: locks every run and then every wake
    /// the deletion cascades to (its subagents' conversations' too, at every depth), in the run and wake lock orders.</summary>
    internal static async Task LockConversationRunsAndWakesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid[] conversations, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(LockConversationRunsAndWakesSql, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversations", conversations);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal async Task<ConversationWakeCandidate?> PeekDueAsync(
        Guid ownerUserId,
        DateTime utcNow,
        CancellationToken cancellationToken,
        IReadOnlyCollection<Guid>? excludedConversationIds = null)
    {
        var sql = $$"""
            WITH active AS (
                SELECT run.id, run.owner_user_id, run.conversation_id,
                       run.status, run.provider_type, run.execution_scope_id,
                       run.channel_origin_event_id, (run.provider_configuration->'useFor')::text AS provider_use_for,
                       harness_esphome_run_origin(run.id,run.owner_user_id) AS voice_origin_run_id,
                       message.user_message_bytes
                FROM runs run
                INNER JOIN LATERAL (
                    SELECT octet_length(content)::bigint AS user_message_bytes
                    FROM messages
                    WHERE run_id=run.id AND role='user'
                    LIMIT 1
                ) message ON TRUE
                WHERE run.owner_user_id=@owner AND run.status IN ('queued','running')
            ), candidate AS (
                SELECT wake.conversation_id, wake.channel_origin_event_id, wake.execution_scope_id,
                       {{EsphomeVoiceLineage.WakeOriginSql}} AS voice_origin_run_id,
                       MIN(wake.wake_at) AS first_wake_at
                FROM conversation_wakes wake
                INNER JOIN conversations conversation
                    ON conversation.id=wake.conversation_id
                   AND conversation.owner_user_id=wake.owner_user_id
                INNER JOIN providers provider
                    ON provider.id=conversation.provider_id
                   AND (provider.owner_user_id IS NULL OR provider.owner_user_id=conversation.owner_user_id)
                LEFT JOIN active
                    ON active.conversation_id=wake.conversation_id
                   AND active.owner_user_id=wake.owner_user_id
                WHERE wake.owner_user_id=@owner AND wake.delivered_at IS NULL AND wake.wake_at <= @now
                  AND provider.enabled
                  AND {{AutonomousWakeSql}}
                  -- Held while a files-and-conversation rewind is pending (TryQueueDueRunAsync rechecks
                  -- under the conversation lock): a held wake is not polled, so the sweep takes no row
                  -- lock for it; redo signals the scheduler, and the next turn revokes the wake.
                  AND NOT {{CodingStore.PendingRewindSql("wake.conversation_id")}}
                  AND NOT (wake.conversation_id=ANY(@excluded_conversation_ids))
                  AND (active.id IS NULL OR active.execution_scope_id=wake.execution_scope_id)
                  AND (active.id IS NULL
                       OR wake.channel_origin_event_id
                          IS NOT DISTINCT FROM active.channel_origin_event_id)
                  AND (active.id IS NULL OR
                       {{EsphomeVoiceLineage.WakeOriginSql}} IS NOT DISTINCT FROM active.voice_origin_run_id)
                  AND (active.id IS NULL OR wake.kind <> 'exec_job' OR EXISTS (
                      SELECT 1 FROM exec_jobs job
                      WHERE job.id=wake.source_id
                        AND job.owner_user_id=wake.owner_user_id
                        AND job.conversation_id=wake.conversation_id
                        AND job.steer_on_complete))
                GROUP BY wake.conversation_id, wake.channel_origin_event_id, wake.execution_scope_id,
                         {{EsphomeVoiceLineage.WakeOriginSql}}
                ORDER BY MIN(wake.wake_at), wake.conversation_id
                LIMIT 1
            )
            SELECT wake.id, wake.owner_user_id, wake.conversation_id,
                   COALESCE(active.provider_type, provider.type),
                   active.id, active.status,
                   wake.kind, CASE WHEN octet_length(wake.content)<=@shown THEN wake.content ELSE '' END, wake.wake_at,
                   timer_source.run_id, active.user_message_bytes,
                   wake.channel_origin_event_id, wake.execution_scope_id,
                   CASE WHEN active.id IS NULL THEN (provider.configuration->'useFor')::text ELSE active.provider_use_for END,
                   candidate.voice_origin_run_id, octet_length(wake.content)::bigint, wake.part_ends
            FROM candidate
            INNER JOIN conversation_wakes wake
                ON wake.conversation_id=candidate.conversation_id
               AND wake.execution_scope_id=candidate.execution_scope_id
               AND wake.channel_origin_event_id
                   IS NOT DISTINCT FROM candidate.channel_origin_event_id
               AND {{EsphomeVoiceLineage.WakeOriginSql}} IS NOT DISTINCT FROM candidate.voice_origin_run_id
               AND wake.delivered_at IS NULL AND wake.wake_at <= @now
            INNER JOIN conversations conversation
                ON conversation.id=wake.conversation_id
               AND conversation.owner_user_id=wake.owner_user_id
            INNER JOIN providers provider
                ON provider.id=conversation.provider_id
               AND (provider.owner_user_id IS NULL OR provider.owner_user_id=conversation.owner_user_id)
               AND provider.enabled
            LEFT JOIN active
                ON active.conversation_id=wake.conversation_id
               AND active.owner_user_id=wake.owner_user_id
            LEFT JOIN tool_executions timer_source
                ON wake.kind='timer' AND timer_source.id=wake.source_id
            WHERE {{AutonomousWakeSql}} AND (active.id IS NULL OR wake.kind <> 'exec_job' OR EXISTS (
                SELECT 1 FROM exec_jobs job
                WHERE job.id=wake.source_id
                  AND job.owner_user_id=wake.owner_user_id
                  AND job.conversation_id=wake.conversation_id
                  AND job.steer_on_complete))
            ORDER BY wake.wake_at, wake.created_at, wake.id
            LIMIT @limit;
            """;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
        command.Parameters.AddWithValue("limit", MaximumBatchSize);
        // Polled while its conversation is busy, so a long content is read only when it is delivered.
        command.Parameters.AddWithValue("shown", ShownWakeBytes);
        command.Parameters.AddWithValue(
            "excluded_conversation_ids",
            excludedConversationIds?.ToArray() ?? []);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        Guid conversationId = default;
        Guid executionScopeId = default;
        string? providerType = null;
        var providerUseFor = ProviderUsage.Unset;
        Guid? activeRunId = null;
        string? activeStatus = null;
        long? activeUserMessageBytes = null;
        Guid? voiceOriginRunId = null;
        var wakes = new List<ConversationWakeRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            if (wakes.Count == 0)
            {
                conversationId = reader.GetGuid(2);
                executionScopeId = reader.GetGuid(12);
                providerType = reader.GetString(3);
                providerUseFor = ProviderUsage.FromStored(reader.IsDBNull(13) ? null : reader.GetString(13));
                activeRunId = reader.IsDBNull(4) ? null : reader.GetGuid(4);
                activeStatus = reader.IsDBNull(5) ? null : reader.GetString(5);
                activeUserMessageBytes = reader.IsDBNull(10) ? null : reader.GetInt64(10);
                voiceOriginRunId = reader.IsDBNull(14) ? null : reader.GetGuid(14);
            }
            wakes.Add(new(
                reader.GetGuid(0), reader.GetString(6), reader.GetString(7),
                reader.GetDateTime(8),
                reader.IsDBNull(11) ? null : reader.GetGuid(11),
                reader.IsDBNull(9) ? null : reader.GetGuid(9),
                reader.IsDBNull(16) ? null : reader.GetFieldValue<int[]>(16), reader.GetInt64(15)));
        }
        return wakes.Count == 0
            ? null
            : new(ownerUserId, conversationId, providerType!, activeRunId,
                activeStatus, activeUserMessageBytes,
                wakes[0].ChannelOriginEventId, wakes.AsReadOnly(), executionScopeId, providerUseFor, voiceOriginRunId);
    }

    // A timed-out steering waiter does not retract an already queued provider offer.
    // Reserve its exact content until receipt or run termination, without holding a
    // database lock across provider I/O. User follow-ups share this capacity budget.
    internal async Task<string?> ReserveSteeringAsync(Guid ownerUserId, Guid wakeId, Guid runId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var run = new NpgsqlCommand($$"""
            SELECT run.id FROM runs run
            JOIN conversation_wakes wake ON wake.id=@wake
              AND wake.owner_user_id=run.owner_user_id AND wake.conversation_id=run.conversation_id
              AND wake.channel_origin_event_id IS NOT DISTINCT FROM run.channel_origin_event_id
              AND wake.execution_scope_id=run.execution_scope_id
              AND {{EsphomeVoiceLineage.WakeOriginSql}} IS NOT DISTINCT FROM
                  harness_esphome_run_origin(run.id,run.owner_user_id)
            WHERE run.id=@run AND run.owner_user_id=@owner AND run.status='running' AND wake.delivered_at IS NULL
              AND {{UnsuppressedWakeSql}}
            FOR UPDATE OF run;
            """, connection, transaction))
        {
            run.Parameters.AddWithValue("owner", ownerUserId);
            run.Parameters.AddWithValue("wake", wakeId);
            run.Parameters.AddWithValue("run", runId);
            if (await run.ExecuteScalarAsync(token) is null) return null;
        }
        string content;
        await using (var wake = new NpgsqlCommand($$"""
            SELECT content FROM conversation_wakes wake WHERE id=@wake AND delivered_at IS NULL AND part_ends IS NULL
              AND {{UnsuppressedWakeSql}}
              AND NOT EXISTS (SELECT 1 FROM team_waits terminal_wait WHERE terminal_wait.run_id=@run)
              AND NOT EXISTS (SELECT 1 FROM exec_jobs awaited WHERE awaited.conversation_id=wake.conversation_id
                  AND awaited.originating_run_id=@run AND awaited.yielded)
            FOR UPDATE;
            """, connection, transaction))
        {
            wake.Parameters.AddWithValue("wake", wakeId);
            wake.Parameters.AddWithValue("run", runId);
            if (await wake.ExecuteScalarAsync(token) is not string value) return null;
            content = value;
        }
        var budget = await ReadSteeringBudgetAsync(connection, transaction, runId, wakeId, token);
        if (!FitsActiveUserMessage(budget.OccupiedBytes, content)) return null;
        if ((await BackgroundFiles.BeyondReplyAsync(connection, transaction, ownerUserId, runId, [wakeId], token)).Count > 0) return null;
        await using (var reserve = new NpgsqlCommand(
            "UPDATE conversation_wakes SET steering_run_id=@run WHERE id=@wake", connection, transaction))
        {
            reserve.Parameters.AddWithValue("run", runId);
            reserve.Parameters.AddWithValue("wake", wakeId);
            await reserve.ExecuteNonQueryAsync(token);
        }
        await transaction.CommitAsync(token);
        return content;
    }

    // Call after acquiring the run row lock. A single fresh snapshot counts both
    // persisted bytes and pending receipts, even as another delivery commits.
    internal static async Task<(string Content, long OccupiedBytes)> ReadSteeringBudgetAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid runId,
        Guid? excludedWakeId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT message.content, octet_length(message.content)::bigint
              + COALESCE((SELECT sum(octet_length(E'\n\n[User steering follow-up]\n' || content))
                  FROM run_steering_requests WHERE run_id=@run AND disposition IN ('steer','boundary')
                    AND delivery_status='pending'), 0)
              + COALESCE((SELECT sum(octet_length(E'\n\n[Harness event delivered during this turn]\n' || content))
                  FROM conversation_wakes WHERE conversation_id=message.conversation_id
                    AND steering_run_id=@run AND delivered_at IS NULL
                    AND id IS DISTINCT FROM @excluded), 0)
            FROM messages message WHERE run_id=@run AND role='user';
            """, connection, transaction);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("excluded", NpgsqlDbType.Uuid, (object?)excludedWakeId ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new InvalidOperationException("Steering requires the run's canonical user message.");
        return (reader.GetString(0), reader.GetInt64(1));
    }

    internal async Task MarkSteeredAsync(
        Guid ownerUserId,
        Guid wakeId,
        Guid runId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // The run before its wake (the wake lock order above): the wake's delivered_run_id takes the run's key lock, which
        // a deletion holds while it waits for the wake.
        await using (var run = new NpgsqlCommand(
            "SELECT 1 FROM runs WHERE id=@run AND owner_user_id=@owner FOR UPDATE;", connection, transaction))
        {
            run.Parameters.AddWithValue("run", runId);
            run.Parameters.AddWithValue("owner", ownerUserId);
            await run.ExecuteNonQueryAsync(cancellationToken);
        }
        string? content;
        await using (var deliver = new NpgsqlCommand("""
            UPDATE conversation_wakes wake
            SET delivered_at=clock_timestamp(), delivery_kind='steer',
                delivered_run_id=@run_id
            FROM runs run
            WHERE wake.id=@id AND wake.delivered_at IS NULL AND wake.steering_run_id=@run_id
              AND run.id=@run_id
              AND wake.owner_user_id=run.owner_user_id
              AND wake.conversation_id=run.conversation_id
              AND wake.execution_scope_id=run.execution_scope_id
              AND wake.channel_origin_event_id
                  IS NOT DISTINCT FROM run.channel_origin_event_id
            RETURNING wake.content;
            """, connection, transaction))
        {
            deliver.Parameters.AddWithValue("id", wakeId);
            deliver.Parameters.AddWithValue("run_id", runId);
            content = (string?)await deliver.ExecuteScalarAsync(cancellationToken);
        }
        if (content is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        await ConversationInputMutation.MarkAppendAsync(
            connection, transaction, "internal_wake", wakeId.ToString(), cancellationToken);
        await using (var append = new NpgsqlCommand("""
            UPDATE messages
            SET content=content || @addition
            WHERE run_id=@run_id AND role='user';
            """, connection, transaction))
        {
            append.Parameters.AddWithValue("run_id", runId);
            append.Parameters.AddWithValue("addition", SteeredAddition(content));
            if (await append.ExecuteNonQueryAsync(cancellationToken) != 1)
                throw new InvalidOperationException(
                    "A steered conversation wake could not be committed to the run transcript.");
        }
        await transaction.CommitAsync(cancellationToken);
    }

    internal async Task<ConversationWakeQueuedRun?> TryQueueDueRunAsync(
        Guid ownerUserId,
        Guid conversationId,
        string expectedProviderType,
        Guid? channelOriginEventId,
        DateTime utcNow,
        CancellationToken cancellationToken,
        Guid? executionScopeId = null,
        Guid? voiceOriginRunId = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Before anything else, as a run claim: the account row first, and a run is queued only for an active account.
        if (!await AccountDirectory.HoldActiveAsync(connection, transaction, ownerUserId, cancellationToken)) return null;
        // Cron scheduling locks its job before its private conversation. Match
        // that order before this method later records cron_job_runs, otherwise a
        // due wake and scheduler tick could each hold the row the other needs.
        await using (var cronOwnership = new NpgsqlCommand("""
            SELECT id
            FROM cron_jobs
            WHERE conversation_id=@conversation_id
              AND owner_user_id=@owner_user_id
            ORDER BY id
            FOR KEY SHARE;
            """, connection, transaction))
        {
            cronOwnership.Parameters.AddWithValue("conversation_id", conversationId);
            cronOwnership.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await using var reader = await cronOwnership.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) { }
        }
        // A subagent member starts only within its parent's active-children limit and its team's active-members limit,
        // decided under the team lock, which comes before the member's conversation row (SubagentStore.LockTeamAsync).
        if (!await SubagentStore.AdmitActivationAsync(connection, transaction, ownerUserId, conversationId, cancellationToken))
            return null;
        await using (var conversation = new NpgsqlCommand("""
            SELECT provider.type, (provider.configuration->'useFor')::text
            FROM conversations conversation
            INNER JOIN providers provider
                ON provider.id=conversation.provider_id
               AND (provider.owner_user_id IS NULL OR provider.owner_user_id=conversation.owner_user_id)
            WHERE conversation.id=@conversation_id
              AND conversation.owner_user_id=@owner_user_id
              AND provider.enabled
            FOR UPDATE OF conversation;
            """, connection, transaction))
        {
            conversation.Parameters.AddWithValue("conversation_id", conversationId);
            conversation.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await using var reader = await conversation.ExecuteReaderAsync(cancellationToken);
            // The sweep judged the type; its Use for may have changed since (ProviderUsage).
            if (!await reader.ReadAsync(cancellationToken) || reader.GetString(0) != expectedProviderType
                || !ProviderUsage.Allows(ProviderUsage.FromStored(reader.IsDBNull(1) ? null : reader.GetString(1)), ProviderPurpose.Chat))
                return null;
        }

        await using (var active = new NpgsqlCommand("""
            SELECT EXISTS (
                SELECT 1 FROM runs
                WHERE conversation_id=@conversation_id
                  AND owner_user_id=@owner_user_id
                  AND status IN ('queued','running'));
            """, connection, transaction))
        {
            active.Parameters.AddWithValue("conversation_id", conversationId);
            active.Parameters.AddWithValue("owner_user_id", ownerUserId);
            if (await active.ExecuteScalarAsync(cancellationToken) is true)
                return null;
        }
        // A pending files-and-conversation rewind holds autonomous turns: their work
        // would continue a timeline whose files were restored. The next user turn
        // applies the rewind and revokes them; a redo releases them.
        if (await _pendingRewinds.FindPendingAsync(connection, transaction, conversationId, cancellationToken) is not null)
            return null;

        if (executionScopeId is null)
        {
            await using var scope = new NpgsqlCommand($$"""
                SELECT wake.execution_scope_id, {{EsphomeVoiceLineage.WakeOriginSql}} FROM conversation_wakes wake
                WHERE wake.owner_user_id=@owner AND wake.conversation_id=@conversation
                  AND wake.delivered_at IS NULL AND wake.wake_at <= @now
                  AND wake.channel_origin_event_id IS NOT DISTINCT FROM @origin
                  AND {{AutonomousWakeSql}}
                ORDER BY wake.wake_at,wake.created_at,wake.id LIMIT 1;
                """, connection, transaction);
            scope.Parameters.AddWithValue("owner", ownerUserId);
            scope.Parameters.AddWithValue("conversation", conversationId);
            scope.Parameters.AddWithValue("now", utcNow);
            scope.Parameters.Add("origin", NpgsqlDbType.Uuid).Value = (object?)channelOriginEventId ?? DBNull.Value;
            await using var reader = await scope.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            executionScopeId = reader.GetGuid(0);
            voiceOriginRunId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        }

        await using (var scopeLock = new NpgsqlCommand("""
            SELECT id FROM execution_scopes
            WHERE id=@scope AND owner_user_id=@owner AND conversation_id=@conversation
            FOR UPDATE;
            """, connection, transaction))
        {
            scopeLock.Parameters.AddWithValue("scope", executionScopeId.Value);
            scopeLock.Parameters.AddWithValue("owner", ownerUserId);
            scopeLock.Parameters.AddWithValue("conversation", conversationId);
            if (await scopeLock.ExecuteScalarAsync(cancellationToken) is null) return null;
        }

        var wakes = new List<ConversationWakeRecord>();
        await using (var due = new NpgsqlCommand($$"""
            SELECT wake.id, wake.kind, wake.content, wake.wake_at, wake.channel_origin_event_id, wake.part_ends
            FROM conversation_wakes wake
            WHERE conversation_id=@conversation_id
              AND owner_user_id=@owner_user_id
              AND delivered_at IS NULL AND wake_at <= @now
              AND channel_origin_event_id IS NOT DISTINCT FROM @channel_origin_event_id
              AND wake.execution_scope_id=@scope
              AND {{EsphomeVoiceLineage.WakeOriginSql}} IS NOT DISTINCT FROM @voice_origin_run_id
              AND {{AutonomousWakeSql}}
            ORDER BY wake_at, created_at, id
            FOR UPDATE
            LIMIT @limit;
            """, connection, transaction))
        {
            due.Parameters.AddWithValue("conversation_id", conversationId);
            due.Parameters.AddWithValue("scope", executionScopeId.Value);
            due.Parameters.AddWithValue("owner_user_id", ownerUserId);
            due.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
            due.Parameters.AddWithValue("limit", MaximumBatchSize);
            due.Parameters.Add("channel_origin_event_id", NpgsqlDbType.Uuid).Value =
                (object?)channelOriginEventId ?? DBNull.Value;
            due.Parameters.Add("voice_origin_run_id", NpgsqlDbType.Uuid).Value =
                (object?)voiceOriginRunId ?? DBNull.Value;
            await using var reader = await due.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                wakes.Add(new(
                    reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                    reader.GetDateTime(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4),
                    PartEnds: reader.IsDBNull(5) ? null : reader.GetFieldValue<int[]>(5)));
            }
        }
        await LeaveBeyondReplyAsync(connection, transaction, ownerUserId, null, wakes, cancellationToken);
        if (wakes.Count == 0) return null;
        // The long events that do not fit the message's uncounted share join it when the run has counted its prompt
        // (TryDeliverAtProviderBoundaryAsync, before its first request).
        long uncounted = LongWakes.UncountedCharacters;
        foreach (var wake in wakes) if (!LongWakes.IsLong(wake)) uncounted -= wake.Content.Length;
        var (taken, withheld, _) = LongWakes.Take(wakes, 0, new(() => uncounted, text => text.Length));

        var member = await IsMemberAsync(connection, transaction, conversationId, cancellationToken);
        var content = BatchContent(taken, member,
            await LeadLinesAsync(connection, transaction, ownerUserId, conversationId, null, taken, member, cancellationToken));
        if (await InsertRunAsync(connection, transaction, ownerUserId, conversationId, executionScopeId.Value, member, content, taken, withheld,
                channelOriginEventId, voiceOriginRunId, cancellationToken) is not { } runId) return null;
        await transaction.CommitAsync(cancellationToken);
        // An outstanding activation keeps SubagentWorker on its active interval.
        if (member) subagentWake?.Signal();
        return new(runId, ownerUserId, conversationId);
    }

    /// <summary>
    /// For a person's Stop of an idle subagent (<see cref="ConversationStop.StopIdleAsync"/>): queues the run that its undelivered
    /// waking messages would start, whatever the limits on subagents at work say, as the caller stops it at once. The messages are
    /// then part of its transcript, and its parent gets the usual report. Null when none would start it. The caller holds the team lock.
    /// </summary>
    internal static async Task<Guid?> QueuePendingMessagesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid conversationId, CancellationToken cancellationToken)
    {
        var wakes = new List<ConversationWakeRecord>();
        Guid scope;
        await using (var pending = new NpgsqlCommand($"""
            SELECT wake.id, wake.content, wake.wake_at, wake.execution_scope_id
            FROM conversation_wakes wake JOIN team_message_deliveries delivery ON delivery.id=wake.source_id AND delivery.wake
            WHERE wake.conversation_id=@conversation AND wake.owner_user_id=@owner AND wake.kind='agent_message' AND wake.delivered_at IS NULL
              AND {UnsuppressedWakeSql} AND NOT {ConversationStop.HeldWakeSql}
            ORDER BY wake.wake_at, wake.created_at, wake.id
            FOR UPDATE OF wake
            LIMIT @limit;
            """, connection, transaction))
        {
            pending.Parameters.AddWithValue("conversation", conversationId);
            pending.Parameters.AddWithValue("owner", ownerUserId);
            pending.Parameters.AddWithValue("limit", MaximumBatchSize);
            await using var reader = await pending.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            scope = reader.GetGuid(3);
            do wakes.Add(new(reader.GetGuid(0), "agent_message", reader.GetString(1), reader.GetDateTime(2), null));
            while (await reader.ReadAsync(cancellationToken));
        }
        var (taken, _, _) = LongWakes.Take(wakes, 0, WakeRoom.Unlimited);
        return await InsertRunAsync(connection, transaction, ownerUserId, conversationId, scope, member: true, BatchContent(taken, member: true),
            taken, [], null, null, cancellationToken);
    }

    // The queued run that takes these wakes, with its message and, for a subagent, its activation; null when none was queued.
    private static async Task<Guid?> InsertRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid conversationId, Guid scope, bool member, string content, IReadOnlyList<ConversationWakeRecord> taken,
        IReadOnlyList<ConversationWakeRecord> withheld, Guid? channelOriginEventId, Guid? voiceOriginRunId, CancellationToken cancellationToken)
    {
        var runId = Guid.NewGuid();
        ConversationWakeRecord[] wakes = [.. taken, .. withheld];
        await using (var queue = new NpgsqlCommand("""
            INSERT INTO runs (
                id, owner_user_id, conversation_id, request_id, status,
                channel_origin_event_id, execution_scope_id, esphome_voice_device_id, esphome_voice_revision,
                esphome_voice_active_memory, esphome_voice_active_memory_summarize, disabled_tools)
            SELECT @run_id, conversation.owner_user_id, conversation.id,
                   @request_id, 'queued', @channel_origin_event_id, @scope,
                   voice.esphome_voice_device_id, voice.esphome_voice_revision,
                   voice.esphome_voice_active_memory, voice.esphome_voice_active_memory_summarize, voice.disabled_tools
            FROM conversations conversation
            INNER JOIN providers provider
                ON provider.id=conversation.provider_id
               AND (provider.owner_user_id IS NULL OR provider.owner_user_id=conversation.owner_user_id)
            LEFT JOIN runs voice ON voice.id=@voice_origin_run_id AND voice.owner_user_id=conversation.owner_user_id
            WHERE conversation.id=@conversation_id
              AND conversation.owner_user_id=@owner_user_id
              AND (@voice_origin_run_id IS NULL OR voice.id IS NOT NULL)
              AND provider.enabled;

            INSERT INTO messages (
                id, owner_user_id, conversation_id, run_id,
                run_sequence, role, content)
            SELECT @message_id, @owner_user_id, @conversation_id,
                   @run_id, 0, 'user', @content
            WHERE EXISTS (
                SELECT 1 FROM runs WHERE id=@run_id AND status='queued');

            INSERT INTO cron_job_runs (
                cron_job_id, run_id, owner_user_id, agent_id, conversation_id,
                scheduled_for)
            SELECT job.id, @run_id, job.owner_user_id, job.agent_id,
                   job.conversation_id, @scheduled_for
            FROM cron_jobs job
            WHERE job.conversation_id=@conversation_id
              AND job.owner_user_id=@owner_user_id
              AND EXISTS (
                  SELECT 1 FROM runs WHERE id=@run_id AND status='queued')
            ON CONFLICT (run_id) DO NOTHING;

            UPDATE conversation_wakes
            SET delivered_at=clock_timestamp(), delivery_kind='turn',
                delivered_run_id=@run_id
            WHERE id=ANY(@wake_ids) AND delivered_at IS NULL
              AND EXISTS (
                SELECT 1 FROM runs WHERE id=@run_id AND status='queued');

            UPDATE conversation_wakes SET offered_run_id=@run_id
            WHERE id=ANY(@withheld_ids) AND delivered_at IS NULL
              AND EXISTS (
                SELECT 1 FROM runs WHERE id=@run_id AND status='queued');
            """, connection, transaction))
        {
            queue.Parameters.AddWithValue("run_id", runId);
            queue.Parameters.AddWithValue("scope", scope);
            queue.Parameters.AddWithValue("message_id", Guid.NewGuid());
            queue.Parameters.AddWithValue("owner_user_id", ownerUserId);
            queue.Parameters.AddWithValue("conversation_id", conversationId);
            queue.Parameters.AddWithValue("request_id", $"wake:{Guid.NewGuid():N}");
            queue.Parameters.AddWithValue("content", content);
            queue.Parameters.AddWithValue("wake_ids", taken.Select(wake => wake.Id).ToArray());
            queue.Parameters.AddWithValue("withheld_ids", withheld.Select(wake => wake.Id).ToArray());
            queue.Parameters.AddWithValue(
                "scheduled_for", NpgsqlDbType.TimestampTz,
                wakes.Min(wake => wake.WakeAt));
            queue.Parameters.Add("channel_origin_event_id", NpgsqlDbType.Uuid).Value =
                (object?)channelOriginEventId ?? DBNull.Value;
            queue.Parameters.Add("voice_origin_run_id", NpgsqlDbType.Uuid).Value =
                (object?)voiceOriginRunId ?? DBNull.Value;
            var affected = await queue.ExecuteNonQueryAsync(cancellationToken);
            if (affected != 2 + wakes.Length
                && affected != 3 + wakes.Length)
                return null;
        }
        if (member)
        {
            // The member's activation: its run's delegation authority, report and settlement (SubagentStore).
            await using var activation = new NpgsqlCommand(SubagentStore.InsertActivationSql, connection, transaction);
            activation.Parameters.AddWithValue("run_id", runId);
            activation.Parameters.AddWithValue("owner_user_id", ownerUserId);
            activation.Parameters.AddWithValue("conversation_id", conversationId);
            activation.Parameters.AddWithValue("wake_ids", wakes.Select(wake => wake.Id).ToArray());
            if (await activation.ExecuteNonQueryAsync(cancellationToken) != 1) return null;
            // A new activation is new activity: an inactivity retirement that was waiting for its cancelled jobs is off (the
            // parent's own retire request, retire_requested_at, stands). Under the team lock (AdmitActivationAsync).
            await using var resumed = new NpgsqlCommand(
                "UPDATE team_members SET retire_deferred_at=NULL WHERE conversation_id=@conversation_id AND owner_user_id=@owner_user_id AND retire_deferred_at IS NOT NULL",
                connection, transaction);
            resumed.Parameters.AddWithValue("conversation_id", conversationId);
            resumed.Parameters.AddWithValue("owner_user_id", ownerUserId);
            await resumed.ExecuteNonQueryAsync(cancellationToken);
        }
        return runId;
    }

    /// <param name="passiveOnly">
    /// Before the run's first request: only what starts no run by itself, the long events this run was queued for, and what a
    /// Stop held for the agent's next turn (<see cref="ConversationStop.HeldForRunSql"/>).
    /// </param>
    /// <param name="room">How much of the long events may go (WakeRoom); null: every one a message can hold.</param>
    internal async Task<ConversationWakeBoundaryDelivery?> TryDeliverAtProviderBoundaryAsync(
        RunWorker.RunClaim claim,
        DateTime utcNow,
        CancellationToken cancellationToken,
        bool passiveOnly = false,
        WakeRoom? room = null)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(_connectionString, claim.OwnerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Status observation and native steering take this same run -> wake
        // lock order. A report is admitted through exactly one durable path.
        // At most steps nothing is due: then the run is not locked, and there is nothing to commit.
        long messageBytes;
        await using (var run = new NpgsqlCommand("""
            SELECT (SELECT octet_length(content)::bigint FROM messages WHERE run_id=run.id AND role='user')
            FROM runs run WHERE run.id=@run_id AND run.owner_user_id=@owner_user_id
                AND run.conversation_id=@conversation_id AND run.status='running'
                AND EXISTS (SELECT 1 FROM conversation_wakes wake
                    WHERE wake.owner_user_id=@owner_user_id AND wake.conversation_id=@conversation_id
                      AND wake.delivered_at IS NULL AND wake.wake_at <= @now)
            FOR UPDATE OF run;
            """, connection, transaction))
        {
            AddRunIdentity(run, claim);
            run.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
            if (await run.ExecuteScalarAsync(cancellationToken) is not long bytes) return null;
            messageBytes = bytes;
        }
        var wakes = new List<ConversationWakeRecord>();
        await using (var due = new NpgsqlCommand($$"""
            SELECT wake.id, wake.kind, wake.content, wake.wake_at,
                   wake.channel_origin_event_id, timer_source.run_id, wake.part_ends, stopped.file
            FROM conversation_wakes wake
            LEFT JOIN tool_executions timer_source
              ON wake.kind='timer' AND timer_source.id=wake.source_id
            CROSS JOIN LATERAL (SELECT {{BackgroundFiles.StoppedSql}} AS file, {{ConversationStop.HeldForRunSql}} AS held) stopped
            WHERE wake.owner_user_id=@owner_user_id
              AND wake.conversation_id=@conversation_id
              AND wake.delivered_at IS NULL AND wake.wake_at <= @now
              AND NOT EXISTS (SELECT 1 FROM team_waits terminal_wait WHERE terminal_wait.run_id=@run_id)
              -- What a stopped run had reserved for a follow-up and not taken is this run's.
              AND (wake.steering_run_id IS NULL OR (stopped.held AND wake.steering_run_id<>@run_id))
              AND wake.execution_scope_id=(SELECT execution_scope_id FROM runs WHERE id=@run_id)
              AND (stopped.file OR {{UnsuppressedWakeSql}})
              AND (NOT @passive_only OR wake.offered_run_id=@run_id OR stopped.held OR NOT {{AutonomousWakeSql}})
              -- One part a turn: what a run took stays in its input, so a second part could not be compacted away for it.
              AND wake.part_run_id IS DISTINCT FROM @run_id
              -- Housekeeping without a channel event (a runtime notice with no source run, a cancelled timer's among them)
              -- answers no event and never starts a run, so any turn takes it.
              AND ((wake.channel_origin_event_id IS NOT DISTINCT FROM (
                  SELECT channel_origin_event_id FROM runs WHERE id=@run_id)
                  AND {{EsphomeVoiceLineage.WakeOriginSql}} IS NOT DISTINCT FROM
                      harness_esphome_run_origin(@run_id,@owner_user_id))
                  OR (wake.kind='runtime' AND wake.channel_origin_event_id IS NULL
                      AND NOT EXISTS (SELECT 1 FROM runs housekeeping_source WHERE housekeeping_source.id=wake.source_id))
                  OR stopped.file OR stopped.held)
              AND (wake.kind <> 'timer' OR timer_source.run_id IS DISTINCT FROM @run_id)
            ORDER BY wake.wake_at, wake.created_at, wake.id
            FOR UPDATE OF wake
            LIMIT @limit;
            """, connection, transaction))
        {
            AddRunIdentity(due, claim);
            due.Parameters.AddWithValue("passive_only", passiveOnly);
            due.Parameters.AddWithValue("now", NpgsqlDbType.TimestampTz, utcNow);
            due.Parameters.AddWithValue("limit", MaximumBatchSize);
            await using var reader = await due.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                wakes.Add(new(
                    reader.GetGuid(0), reader.GetString(1),
                    reader.GetBoolean(7) ? BackgroundFiles.StoppedNote + reader.GetString(2) : reader.GetString(2),
                    reader.GetDateTime(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4),
                    reader.IsDBNull(5) ? null : reader.GetGuid(5),
                    reader.IsDBNull(6) ? null : reader.GetFieldValue<int[]>(6)));
            }
        }
        await LeaveBeyondReplyAsync(connection, transaction, claim.OwnerUserId, claim.Id, wakes, cancellationToken);
        if (wakes.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        Task<string?> LinesAsync(IReadOnlyList<ConversationWakeRecord> batch) =>
            LeadLinesAsync(connection, transaction, claim.OwnerUserId, claim.ConversationId, claim.Id, batch, claim.IsSubagent, cancellationToken);
        room ??= WakeRoom.Unlimited;
        var (taken, held, partEnd) = LongWakes.Take(wakes, messageBytes, room);
        var heldLines = await LinesAsync(held);
        var withheld = held.Select(wake => new WithheldWake(wake.Id,
            BoundaryAddition(BatchContent([wake with { Content = LongWakes.Render(wake, wake.Content.Length) }], claim.IsSubagent, heldLines)).TrimStart('\n'),
            LongWakes.Remaining(wake))).ToList();
        if (taken.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new("", 0, withheld);
        }

        var content = BatchContent(taken, claim.IsSubagent, await LinesAsync(taken))
            // Said once, by the delivery that decided about all of them.
            + (withheld.Count > 0 && (room.Counted ?? (object?)room.PartOf) is not null ? LongWakes.StillWaiting(withheld.Count) : "");
        var addition = BoundaryAddition(content);
        await ConversationInputMutation.MarkAppendAsync(
            connection, transaction, "internal_wake", string.Join(',', taken.Select(wake => wake.Id)), cancellationToken);
        await using (var append = new NpgsqlCommand("""
            UPDATE messages message
            SET content=message.content || @addition
            FROM runs run
            WHERE message.run_id=@run_id AND message.role='user'
              AND run.id=@run_id AND run.owner_user_id=@owner_user_id
              AND run.conversation_id=@conversation_id AND run.status='running'
              AND octet_length(message.content)
                  <= @maximum_message_bytes - octet_length(@addition);
            """, connection, transaction))
        {
            AddRunIdentity(append, claim);
            append.Parameters.AddWithValue("addition", addition);
            append.Parameters.AddWithValue("maximum_message_bytes", MaximumMessageBytes);
            if (await append.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                return null;
            }
        }
        if (passiveOnly)
        {
            // Before the run's first request, which sends it with the input: it was never a message of its own (DeliveredInput).
            await using var initial = new NpgsqlCommand(
                "UPDATE messages SET delivered_inputs=NULL WHERE run_id=@run_id AND role='user' AND owner_user_id=@owner_user_id AND conversation_id=@conversation_id",
                connection, transaction);
            AddRunIdentity(initial, claim);
            await initial.ExecuteNonQueryAsync(cancellationToken);
        }

        // What this turn leaves due starts another when it succeeds, also when a turn before it failed.
        if (withheld.Count > 0 || partEnd is not null)
        {
            await using var offered = new NpgsqlCommand(
                "UPDATE conversation_wakes SET offered_run_id=@run_id WHERE id=ANY(@left) AND owner_user_id=@owner_user_id AND conversation_id=@conversation_id AND offered_run_id IS NOT NULL",
                connection, transaction);
            AddRunIdentity(offered, claim);
            offered.Parameters.AddWithValue("left", (Guid[])[.. withheld.Select(wake => wake.Id), .. partEnd is null ? [] : new[] { room.PartOf!.Value }]);
            await offered.ExecuteNonQueryAsync(cancellationToken);
        }
        // A part that is not the last leaves its event due.
        await using var deliver = new NpgsqlCommand("""
            UPDATE conversation_wakes
            SET delivered_at=CASE WHEN id=@part THEN NULL ELSE clock_timestamp() END,
                delivery_kind=CASE WHEN id=@part THEN NULL ELSE 'boundary' END,
                delivered_run_id=CASE WHEN id=@part THEN NULL ELSE @run_id END,
                part_ends=CASE WHEN id=@part THEN array_append(part_ends,@part_end) ELSE part_ends END,
                part_run_id=CASE WHEN id=@part THEN @run_id ELSE part_run_id END
            WHERE id=ANY(@wake_ids) AND delivered_at IS NULL
              AND EXISTS (
                  SELECT 1 FROM runs
                  WHERE id=@run_id AND owner_user_id=@owner_user_id
                    AND conversation_id=@conversation_id AND status='running');
            """, connection, transaction);
        AddRunIdentity(deliver, claim);
        deliver.Parameters.AddWithValue("wake_ids", taken.Select(wake => wake.Id).ToArray());
        deliver.Parameters.Add("part", NpgsqlDbType.Uuid).Value = partEnd is null ? DBNull.Value : room.PartOf!.Value;
        deliver.Parameters.Add("part_end", NpgsqlDbType.Integer).Value = (object?)partEnd ?? DBNull.Value;
        if (await deliver.ExecuteNonQueryAsync(cancellationToken) != taken.Count)
            throw new InvalidOperationException(
                "Conversation wakes could not be delivered at the active provider boundary.");

        await transaction.CommitAsync(cancellationToken);
        // The stored text, as a rebuilt prompt sends it (DeliveredInput).
        return new(addition.TrimStart('\n'), taken.Count, withheld, taken.Any(LongWakes.IsLong));
    }

    // A provider that keeps its own context has no exact count, so its long events are judged by about three bytes to a token
    // (code and prose take more) against what its last report left free. It also takes no more than half of what a native
    // context may hold as text (HarnessProviderLimits.MaxNativeContextContentBytes), as a new thread repeats it.
    private const int EstimatedBytesPerToken = 3;
    private const int MaximumNativeMessageBytes = HarnessProviderLimits.MaxNativeContextContentBytes / 2;
    // The smallest part that is worth a turn: a context without this much left is compacted by its provider before the turn.
    private const int MinimumNativeBytes = 12_000;
    private const long UnreportedFreeTokens = 100_000;

    // What the last report in this run's scope, since its context was last cleared, left free beyond an eighth kept for the
    // turn's own work.
    private async Task<long> ReadNativeFreeBytesAsync(Guid ownerUserId, Guid runId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, token);
        await using var command = new NpgsqlCommand("""
            SELECT previous.provider_context_maximum_tokens*7/8-previous.provider_context_tokens
            FROM runs run JOIN execution_scopes scope ON scope.id=run.execution_scope_id
            JOIN runs previous ON previous.conversation_id=run.conversation_id AND previous.execution_scope_id=run.execution_scope_id
            WHERE run.id=@run AND run.owner_user_id=@owner AND previous.provider_context_maximum_tokens IS NOT NULL
              AND (scope.context_reset_at >= previous.created_at) IS NOT TRUE
            ORDER BY previous.created_at DESC,previous.id DESC LIMIT 1;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return (await command.ExecuteScalarAsync(token) is long reported ? reported : UnreportedFreeTokens) * EstimatedBytesPerToken;
    }

    /// <summary>
    /// Whether this event may join a running native turn. A long one only when it takes at most half of what the last report left
    /// free, as the turn has used some of that since; otherwise, and for the later parts of one, it waits for the turn's end.
    /// </summary>
    internal async Task<bool> MaySteerAsync(ConversationWakeCandidate candidate, ConversationWakeRecord wake, CancellationToken token)
    {
        if (candidate is not { ActiveRunId: { } run, ActiveUserMessageBytes: { } occupied } || wake.PartEnds is not null) return false;
        var bytes = wake.StoredBytes ?? Encoding.UTF8.GetByteCount(wake.Content);
        return bytes <= ShownWakeBytes ? FitsActiveUserMessage(occupied, wake.Content)
            : bytes <= MaximumNativeMessageBytes - occupied
                && bytes <= await ReadNativeFreeBytesAsync(candidate.OwnerUserId, run, token) / 2;
    }

    /// <summary>
    /// The start of a run whose provider keeps its own context: every passive event, and of the long ones this run was queued for
    /// as many as the estimate allows, or the next part of the oldest.
    /// </summary>
    internal async Task<ConversationWakeBoundaryDelivery?> DeliverByEstimateAsync(RunWorker.RunClaim claim, DateTime utcNow, CancellationToken token)
    {
        var free = Math.Clamp(await ReadNativeFreeBytesAsync(claim.OwnerUserId, claim.Id, token), MinimumNativeBytes, MaximumNativeMessageBytes);
        var delivery = await TryDeliverAtProviderBoundaryAsync(claim, utcNow, token, passiveOnly: true, room: new(() => free));
        if (delivery is not { Withheld: [var oldest, ..] } || delivery.TookLong) return delivery;
        var bytes = Encoding.UTF8.GetByteCount(oldest.Remaining);
        var characters = (int)Math.Max(1, oldest.Remaining.Length * Math.Max(free / 2, MinimumNativeBytes) / bytes);
        var part = await TryDeliverAtProviderBoundaryAsync(claim, utcNow, token, passiveOnly: true,
            room: new(() => 0, PartOf: oldest.Id, PartCharacters: characters));
        return part is null ? delivery : part with { Count = part.Count + delivery.Count };
    }

    // Each active owner's earliest autonomous wake, read only for owners with an undelivered wake: an idle pass is
    // one statement. An owner whose earliest is not yet due has nothing PeekDueAsync could return, so it is not visited.
    internal async Task<OwnerSchedule> ReadScheduleAsync(
        DateTime utcNow,
        TimeSpan maximumDelay,
        CancellationToken cancellationToken)
    {
        var due = new List<Guid>();
        DateTime? earliest = null;
        foreach (var ownerUserId in await AccountDirectory.OwnersWithPendingWakesAsync(_connectionString, cancellationToken))
        {
            if (await ReadNextWakeAsync(ownerUserId, cancellationToken) is not { } next) continue;
            if (earliest is null || next < earliest) earliest = next;
            if (next <= utcNow) due.Add(ownerUserId);
        }
        return new(due, OwnerSchedule.DelayUntil(earliest, utcNow, maximumDelay));
    }

    // Every idle pass reads it for each owner with an undelivered wake, and planning it (about 2.3 ms) costs more than
    // running it (0.1-2.4 ms for 0-500 wakes), so it runs prepared, on its generic plan.
    private static readonly string NextWakeSql = $$"""
        SELECT MIN(wake.wake_at)
        FROM conversation_wakes wake
        INNER JOIN conversations conversation
            ON conversation.id=wake.conversation_id
           AND conversation.owner_user_id=wake.owner_user_id
        INNER JOIN providers provider
            ON provider.id=conversation.provider_id
           AND (provider.owner_user_id IS NULL OR provider.owner_user_id=conversation.owner_user_id)
        WHERE wake.owner_user_id=@owner AND wake.delivered_at IS NULL AND provider.enabled
          AND {{AutonomousWakeSql}}
          AND NOT {{CodingStore.PendingRewindSql("wake.conversation_id")}};
        """;

    private async Task<DateTime?> ReadNextWakeAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.GenericPlanScopeAsync(_connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(NextWakeSql, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await command.PrepareAsync(cancellationToken);
        return await command.ExecuteScalarAsync(cancellationToken) is DateTime next ? next : null;
    }

    // What stays due starts the next turn, whose reply has room again.
    private static async Task LeaveBeyondReplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid? run,
        List<ConversationWakeRecord> wakes, CancellationToken token)
    {
        if (wakes.All(wake => wake.Kind != "exec_job")) return;
        var beyond = await BackgroundFiles.BeyondReplyAsync(connection, transaction, owner, run, [.. wakes.Select(wake => wake.Id)], token);
        wakes.RemoveAll(wake => beyond.Contains(wake.Id));
    }

    private static async Task<bool> IsMemberAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversation,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM team_members WHERE conversation_id=@conversation)",
            connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        return await command.ExecuteScalarAsync(token) is true;
    }

    // With subagent reports, a coding conversation's main agent also reads who is still at work and what to do next (CodingLead).
    private static Task<string?> LeadLinesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId, Guid conversation,
        Guid? runId, IReadOnlyList<ConversationWakeRecord> wakes, bool member, CancellationToken token) =>
        member || !wakes.Any(wake => wake.Kind == "subagent") ? Task.FromResult<string?>(null)
            : CodingLead.ReportLinesAsync(connection, transaction, ownerUserId, conversation, runId, token);

    // A subagent member's events are its team's messages (its task prompt first) and its wait's timeout: delivered as
    // they are, without the events header that an agent's other events carry.
    internal static string BatchContent(IReadOnlyList<ConversationWakeRecord> wakes, bool member, string? leadLines = null)
    {
        if (wakes.Count == 0) return LongWakes.Announcement;
        if (member && wakes.All(wake => wake.Kind is "agent_message" or "team_wait"))
            return string.Join("\n\n---\n\n", wakes.Select(wake => wake.Content));
        // The header's two times show any delay. Scheduler internals (poll interval, batch size, worker counts) were
        // about 70 tokens in every batch and gave the model nothing to act on.
        // Whole seconds: a round-trip timestamp's seven fractional digits cost about 8 tokens each and tell the model nothing.
        static string Time(DateTime value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        return $"[Harness events: {wakes.Count} ready; oldest ready {Time(wakes.Min(w => w.WakeAt))}; assembled {Time(DateTime.UtcNow)}]\n" +
               "Events can arrive late while the conversation is busy; none is dropped.\n\n" +
               string.Join("\n\n---\n\n", wakes.Select(wake => wake.Content)) +
               "\n\nHandle relevant events together; do not merely acknowledge them." + (leadLines is null ? "" : "\n" + leadLines);
    }

    internal static bool FitsActiveUserMessage(long existingBytes, string content) =>
        existingBytes <= MaximumMessageBytes -
            Encoding.UTF8.GetByteCount(SteeredAddition(content));

    private static string SteeredAddition(string content) =>
        "\n\n[Harness event delivered during this turn]\n" + content;

    private static string BoundaryAddition(string content) =>
        "\n\n[Harness event delivered between provider calls]\n" + content;

    /// <summary>What was added to a run's input message (<see cref="DeliveredMessages"/>) without what set it apart there.</summary>
    internal static string WithoutAddition(string addition)
    {
        var content = addition.TrimStart('\n');
        return content.StartsWith("[Harness event delivered ", StringComparison.Ordinal) && content.IndexOf('\n') is >= 0 and var end
            ? content[(end + 1)..] : content;
    }

    private static string ExecCompletionContent(
        Guid jobId,
        Guid conversationId,
        string command,
        string status,
        DateTime completedAt,
        int? exitCode,
        string? error,
        long stdoutBytes,
        long stderrBytes,
        MovedCommandNotice? moved)
    {
        var compactCommand = string.Join(' ', command.Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (compactCommand.Length > 300) compactCommand = TextBounds.Truncate(compactCommand, 299) + "…";
        var compactError = error is null
            ? null
            : string.Join(' ', error.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (compactError?.Length > 300) compactError = TextBounds.Truncate(compactError, 299) + "…";
        var interrupted = status == "interrupted";
        var heading = (interrupted ? "[Harness background job interrupted]\n" : "[Harness background job completed]\n") +
               $"Job ID: {jobId:D}\n" +
               $"Status: {status}\n" +
               $"Command: {compactCommand}\n" +
               $"{(interrupted ? "Interrupted" : "Completed")} at: {YieldUntilTool.FormatUtc(completedAt)}\n" +
               (exitCode is null ? "" : $"Exit code: {exitCode}\n") +
               (compactError is null ? "" : $"Error: {compactError}\n");
        if (moved is not null) return heading + moved.Describe(conversationId, jobId, status);
        return heading +
               $"Captured output: stdout {stdoutBytes} bytes; stderr {stderrBytes} bytes\n\n" +
               $"Use exec_status with job_id {jobId:D} only if the output is relevant. " +
               (interrupted
                   ? "Informational notice, not successful completion. Do not resume finished work or restart the job unless the current user task requires it."
                   : "Continue the existing task; do not merely acknowledge this event.");
    }

    private static void EnsureContent(string content, int maximum = MaximumContentCharacters)
    {
        if (string.IsNullOrWhiteSpace(content) || content.Length > maximum)
            throw new InvalidOperationException("Conversation wake content exceeded its durable bound.");
    }

    private static void AddRunIdentity(NpgsqlCommand command, RunWorker.RunClaim claim)
    {
        command.Parameters.AddWithValue("run_id", claim.Id);
        command.Parameters.AddWithValue("owner_user_id", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation_id", claim.ConversationId);
    }
}

internal sealed class ConversationWakeWorker(
    ConversationWakeStore store,
    ConversationWakeSignal wakeSignal,
    RunWorkerWakeSignal runWorkerWakeSignal,
    RunSteeringCoordinator steeringCoordinator,
    ProviderPluginDescriptorCatalog providerPlugins,
    AssistantDeltaBroadcaster deltaBroadcaster,
    DatabaseInitializationReadiness readiness,
    ServerRecoveryReadiness runtimeReadiness,
    TimeProvider timeProvider,
    ILogger<ConversationWakeWorker> logger) : BackgroundService
{
    private static readonly TimeSpan FallbackInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BlockedInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SteeringHandoffTimeout = TimeSpan.FromSeconds(15);
    // Per owner, each sweep: every due owner is visited, so one owner's backlog cannot hold back another's.
    private const int MaximumActionsPerOwner = 64;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await readiness.WaitAsync(stoppingToken);
            await runtimeReadiness.WaitAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var schedule = await store.ReadScheduleAsync(
                        timeProvider.GetUtcNow().UtcDateTime,
                        FallbackInterval,
                        stoppingToken);
                    var progressed = false;
                    var blockedConversations = new HashSet<Guid>();
                    foreach (var ownerUserId in schedule.DueOwners)
                        progressed |= await SweepOwnerAsync(ownerUserId, blockedConversations, stoppingToken);

                    if (progressed)
                    {
                        await Task.Yield();
                        continue;
                    }
                    var delay = schedule.Delay;
                    if (delay <= TimeSpan.Zero) delay = BlockedInterval;
                    await wakeSignal.WaitAsync(delay, stoppingToken);
                }
                catch (Exception exception) when (DatabaseFailure.IsTransient(exception))
                {
                    // Every wake is durable and each step commits or rolls back whole. Ending the worker would stop the
                    // server, and every active run with it, for a deadlock or a lost connection the next sweep recovers from.
                    if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(exception, "Conversation wake storage is unavailable; due wakes remain pending");
                    await Task.Delay(BlockedInterval, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal hosted-service shutdown.
        }
        catch (Exception exception)
        {
            if (logger.IsEnabled(LogLevel.Critical)) logger.LogCritical(exception, "Conversation wake scheduler stopped unexpectedly");
            throw;
        }
    }

    private async Task<bool> SweepOwnerAsync(Guid ownerUserId, HashSet<Guid> blockedConversations, CancellationToken stoppingToken)
    {
        var progressed = false;
        for (var index = 0; index < MaximumActionsPerOwner; index++)
        {
            var candidate = await store.PeekDueAsync(
                ownerUserId,
                timeProvider.GetUtcNow().UtcDateTime,
                stoppingToken,
                blockedConversations);
            if (candidate is null) break;
            if (!providerPlugins.TryGet(candidate.ProviderType, out var descriptor)
                || !descriptor.Supports(ProviderPurpose.Chat, candidate.ProviderUseFor))
            {
                blockedConversations.Add(candidate.ConversationId);
                continue;
            }

            if (candidate.ActiveRunId is Guid activeRunId)
            {
                if (candidate.ActiveRunStatus != "running"
                    || !descriptor.Supports(ProviderCapabilities.RunSteering))
                {
                    blockedConversations.Add(candidate.ConversationId);
                    continue;
                }
                // A timer must end its own originating turn before it can wake
                // that conversation. Other due events may still steer that run.
                ConversationWakeRecord? wake = null;
                foreach (var item in candidate.Wakes)
                    if ((item.Kind != "timer" || item.OriginatingRunId != activeRunId)
                        && await store.MaySteerAsync(candidate, item, stoppingToken))
                    {
                        wake = item;
                        break;
                    }
                if (wake is null)
                {
                    blockedConversations.Add(candidate.ConversationId);
                    continue;
                }
                var reservedContent = await store.ReserveSteeringAsync(ownerUserId, wake.Id, activeRunId, stoppingToken);
                if (reservedContent is null)
                {
                    blockedConversations.Add(candidate.ConversationId);
                    continue;
                }
                var accepted = false;
                using (var handoff = CancellationTokenSource.CreateLinkedTokenSource(
                           stoppingToken))
                {
                    handoff.CancelAfter(SteeringHandoffTimeout);
                    try
                    {
                        accepted = await steeringCoordinator.TrySteerAsync(
                            activeRunId,
                            $"wake:{wake.Id:N}",
                            reservedContent,
                            handoff.Token);
                    }
                    catch (OperationCanceledException)
                        when (!stoppingToken.IsCancellationRequested)
                    {
                        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                            "Conversation wake {WakeId} timed out while steering run {RunId}",
                            wake.Id, activeRunId);
                    }
                    catch (Exception exception)
                        when (!stoppingToken.IsCancellationRequested)
                    {
                        if (logger.IsEnabled(LogLevel.Warning)) logger.LogWarning(
                            exception,
                            "Conversation wake {WakeId} could not steer run {RunId}",
                            wake.Id, activeRunId);
                    }
                }
                if (!accepted)
                {
                    blockedConversations.Add(candidate.ConversationId);
                    continue;
                }
                await store.MarkSteeredAsync(ownerUserId, wake.Id, activeRunId, stoppingToken);
                deltaBroadcaster.NotifyDurableStateChanged(
                    candidate.OwnerUserId, candidate.ConversationId);
                progressed = true;
                continue;
            }

            var queued = await store.TryQueueDueRunAsync(
                candidate.OwnerUserId,
                candidate.ConversationId,
                candidate.ProviderType,
                candidate.ChannelOriginEventId,
                timeProvider.GetUtcNow().UtcDateTime,
                stoppingToken, candidate.ExecutionScopeId, candidate.VoiceOriginRunId);
            if (queued is null)
            {
                blockedConversations.Add(candidate.ConversationId);
                continue;
            }
            runWorkerWakeSignal.Signal();
            deltaBroadcaster.NotifyDurableStateChanged(
                queued.OwnerUserId, queued.ConversationId);
            progressed = true;
        }
        return progressed;
    }
}

/// <summary>
/// The timer a conversation waits on after yield_until, for the Chat page: read it (the earliest one still standing: a
/// Stop revokes a timer, and a revoked one is not shown) and cancel it. Cancelling deletes the wake, so nothing resumes
/// the conversation; the transcript keeps the "Paused until …" reply.
/// </summary>
internal static class ConversationWakeEndpoints
{
    internal static void MapConversationWakes(this WebApplication app)
    {
        app.MapGet("/api/conversations/{conversationId:guid}/pending-wake", ReadAsync);
        app.MapDelete("/api/conversations/{conversationId:guid}/pending-wake/{wakeId:guid}", CancelAsync);
    }

    internal sealed record PendingWake(Guid Id, DateTime WakeAt, string? Reason);

    internal static async Task<(bool Found, PendingWake? Wake)> ReadPendingAsync(string connectionString, Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner);
            SELECT wake.id, wake.wake_at, wake.content
            FROM conversation_wakes wake
            WHERE wake.owner_user_id=@owner AND wake.conversation_id=@conversation AND wake.kind='timer'
              AND wake.delivered_at IS NULL AND wake.steering_run_id IS NULL
              AND {ConversationWakeStore.UnsuppressedWakeSql}
            ORDER BY wake.wake_at, wake.created_at, wake.id LIMIT 1;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        if (!reader.GetBoolean(0)) return (false, null);
        await reader.NextResultAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return (true, null);
        return (true, new(reader.GetGuid(0), reader.GetDateTime(1), Reason(reader.GetString(2))));
    }

    // The timer's notice (YieldUntilTool.WakeContent) carries the reason on its own line.
    internal static string? Reason(string content)
    {
        const string Label = "\nReason: ";
        var start = content.IndexOf(Label, StringComparison.Ordinal);
        if (start < 0) return null;
        start += Label.Length;
        var end = content.IndexOf("\n\n", start, StringComparison.Ordinal);
        var reason = (end < 0 ? content[start..] : content[start..end]).Trim();
        return reason.Length == 0 ? null : reason;
    }

    /// <summary>
    /// Deletes the timer if it has not fired (or been handed to a running turn); false when there is none to cancel. A timer
    /// that still stood in the conversation's own scope leaves a passive notice in its place (a runtime wake: it starts no run
    /// and reaches the next turn at its input, whatever channel event that turn answers), so the agent does not go on
    /// believing it will be woken.
    /// </summary>
    internal static async Task<bool> CancelPendingAsync(string connectionString, Guid ownerUserId, Guid conversationId, Guid wakeId,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand($"""
            WITH timer AS (
                SELECT wake.id, wake.execution_scope_id, {ConversationWakeStore.UnsuppressedWakeSql} AS standing
                FROM conversation_wakes wake
                WHERE wake.id=@wake AND wake.owner_user_id=@owner AND wake.conversation_id=@conversation AND wake.kind='timer'
                  AND wake.delivered_at IS NULL AND wake.steering_run_id IS NULL
                FOR UPDATE OF wake),
            cancelled AS (
                DELETE FROM conversation_wakes cancelled_wake USING timer WHERE cancelled_wake.id=timer.id
                RETURNING timer.id, timer.execution_scope_id, timer.standing),
            noticed AS (
                -- Its source is the timer's own id, which no run has: an ordinary scope's runtime notice that never wakes.
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at)
                SELECT gen_random_uuid(),@owner,@conversation,cancelled.execution_scope_id,'runtime',cancelled.id,@notice,clock_timestamp()
                FROM cancelled JOIN execution_scopes scope ON scope.id=cancelled.execution_scope_id AND scope.kind='ordinary'
                WHERE cancelled.standing
                ON CONFLICT (kind,source_id) DO NOTHING)
            SELECT count(*) FROM cancelled;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("wake", wakeId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("notice", YieldUntilTool.CancelledContent(wakeId));
        return await command.ExecuteScalarAsync(cancellationToken) is 1L;
    }

    private static async Task<IResult> ReadAsync(Guid conversationId, HttpContext context, IConfiguration configuration,
        CurrentIdentity currentIdentity, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var (found, wake) = await ReadPendingAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, conversationId, cancellationToken);
        return found ? Results.Ok(new { wake }) : ApiErrors.NotFound("conversation");
    }

    private static async Task<IResult> CancelAsync(Guid conversationId, Guid wakeId, IConfiguration configuration, CurrentIdentity currentIdentity,
        AssistantDeltaBroadcaster broadcaster, CronJobWakeSignal cronWake, CancellationToken cancellationToken)
    {
        if (!await CancelPendingAsync(configuration.GetConnectionString("Postgres")!, currentIdentity.User.Id, conversationId, wakeId, cancellationToken))
            return Results.Conflict(new { error = "This timer has already fired or was cancelled.", code = "wake_not_pending" });
        broadcaster.NotifyDurableStateChanged(currentIdentity.User.Id, conversationId);
        // A one-shot job's own timer held its retirement.
        cronWake.Signal();
        return Results.NoContent();
    }
}
