using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Subagent teams (docs/design/subagents.md, docs/execution.md#subagents). A member (team_members) is one
/// child agent, at a depth below the team's root (a member below the nesting limit creates members of its own); each of
/// its runs is an activation (subagent_tasks, keyed by the child run's id), which owns that run's delegation authority,
/// report and cleanup settlement as one delegation always did. Members are started, resumed and asked through agent
/// messages (team_message_deliveries + conversation_wakes kind agent_message), which the wake scheduler turns into
/// activations within the parent's active-children limit and the team's active-members limit
/// (ConversationWakeStore.TryQueueDueRunAsync, InsertActivationSql). Agents message their parent, children and siblings
/// directly and everyone through the team board (posts numbered per team; a reply is pushed to the post's author; other
/// posts reach agents as digest lines in their next status, TeamStatusAsync). Runs remain authoritative for execution state.
/// </summary>
internal sealed class SubagentStore(
    IConfiguration configuration,
    RunCancellationCoordinator cancellation,
    ConversationWakeSignal conversationWake,
    AssistantDeltaBroadcaster broadcaster,
    ExecJobStore execJobs,
    SubagentWakeSignal? wake = null,
    IOwnerRuntimes? owners = null,
    ILogger<SubagentStore>? logger = null)
{
    // The parent conversation's live list (ReadListAsync) and a status listing.
    internal const int MaximumListed = 32;
    internal const int MaximumStatusItems = 16;
    internal const int MaximumListedErrorCharacters = 500;
    // An activation its parent cancelled ends without a report: the parent already knows, and a report would wake it.
    internal const string ParentCancelledReason = "Cancelled by its parent.";
    // The user stopped the member (ConversationStop): its report says so, so the parent does not take the cancellation for a
    // fault and start the same work again. The only reason an activation can have whose run succeeded: it had ended to wait.
    internal const string UserStoppedReason = "Stopped by the user.";

    /// <summary>
    /// Records that the user cancelled this run, when it is a member's activation (no effect on any other run). A wait that the
    /// run was about to end for ends with it, so the activation is reported.
    /// </summary>
    internal static async Task MarkUserStoppedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid ownerUserId,
        Guid runId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            WITH stopped AS (
                UPDATE subagent_tasks SET cancellation_reason=COALESCE(cancellation_reason,@reason),ended_waiting=FALSE
                WHERE id=@run AND owner_user_id=@owner RETURNING id)
            DELETE FROM team_waits WHERE owner_user_id=@owner AND run_id IN (SELECT id FROM stopped);
            """, connection, transaction);
        command.Parameters.AddWithValue("reason", UserStoppedReason);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await command.ExecuteNonQueryAsync(token);
    }
    // Likewise an activation of a member whose creation a rewind hid: that turn no longer exists for the parent.
    internal const string RewoundReason = "Its creation was rewound.";
    // Reported (not silent): its parent must learn why the work stopped.
    internal const string BudgetReason = "Stopped: the team's token budget for this turn is used up.";
    internal static readonly TimeSpan ActiveInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DeferredRetirementInterval = TimeSpan.FromSeconds(30);
    // The legacy (schema 10) shape; SubagentSchema (schema 11) turns it into the activation table.
    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS subagent_tasks (
            id uuid PRIMARY KEY REFERENCES runs(id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users(id) ON DELETE CASCADE,
            parent_conversation_id uuid NOT NULL,
            parent_run_id uuid NOT NULL,
            parent_execution_scope_id uuid NOT NULL,
            child_conversation_id uuid NOT NULL UNIQUE,
            creation_tool_id uuid NOT NULL UNIQUE REFERENCES tool_executions(id) ON DELETE CASCADE,
            title text NOT NULL CHECK(char_length(title) BETWEEN 1 AND 100),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            settled_at timestamptz,
            cancellation_reason text,
            cleanup_error text,
            summary text,
            reported_at timestamptz,
            FOREIGN KEY(parent_conversation_id,owner_user_id) REFERENCES conversations(id,owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY(child_conversation_id,owner_user_id) REFERENCES conversations(id,owner_user_id) ON DELETE CASCADE,
            FOREIGN KEY(parent_run_id,owner_user_id,parent_conversation_id) REFERENCES runs(id,owner_user_id,conversation_id) ON DELETE CASCADE,
            FOREIGN KEY(id,owner_user_id,child_conversation_id) REFERENCES runs(id,owner_user_id,conversation_id) ON DELETE CASCADE,
            CHECK(child_conversation_id <> parent_conversation_id)
        );
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_scope_idx ON subagent_tasks(parent_execution_scope_id,created_at,id);
        CREATE INDEX IF NOT EXISTS subagent_tasks_unreported_idx ON subagent_tasks(created_at,id) WHERE reported_at IS NULL;
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_conversation_idx ON subagent_tasks(parent_conversation_id,created_at,id);
        -- Parent-scoped probes of unreported activations, and the activations a parent run authorized (the parent_run_id
        -- foreign key's cascade from runs).
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_unreported_idx ON subagent_tasks(parent_conversation_id) WHERE reported_at IS NULL;
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_run_idx ON subagent_tasks(parent_run_id);
        -- Tells a conversation's continuation runs (wake deliveries) from the runs that start a turn (memory and skill provenance).
        CREATE INDEX IF NOT EXISTS conversation_wakes_turn_run_idx ON conversation_wakes(delivered_run_id) WHERE delivery_kind='turn';
        """;

    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Postgres configuration is required.");

    // ---- Shared SQL: one definition for every reader, keyed by a team_members alias. ----

    // The member holds one of its parent's active-children slots: an activation queued, running or not yet settled. Never
    // true for a retired member: it retires only with no slot occupied (RetirableSql, or subagent retire's running check,
    // both under the team lock) and gets no activation afterwards (InsertActivationSql, AdmitActivationAsync), and an
    // activation's run status and settlement only move forward. Slot counts therefore skip retired members.
    internal static string OccupiesSlotSql(string member) => $"""
        EXISTS (SELECT 1 FROM subagent_tasks slot_task JOIN runs slot_run ON slot_run.id=slot_task.id
            WHERE slot_task.member_id={member}.id AND (slot_run.status IN ('queued','running') OR slot_task.settled_at IS NULL))
        """;

    // An undelivered addressed message that will wake (start or resume) the member; not one that a Stop holds for its next turn.
    internal static string PendingWakeMessageSql(string member) => $"""
        EXISTS (SELECT 1 FROM conversation_wakes wake
            JOIN team_message_deliveries pending_delivery ON pending_delivery.id=wake.source_id
            WHERE wake.conversation_id={member}.conversation_id AND wake.kind='agent_message'
              AND wake.delivered_at IS NULL AND pending_delivery.wake AND NOT {ConversationStop.HeldWakeSql})
        """;

    // Work its parent still expects from the member: an activation not yet reported, or a message about to start one.
    // team.wait(for: all) holds the parent's report wakes while any child is outstanding (ConversationWakeStore).
    // A member waiting for its own children's reports (team wait while they are out, or a run that ended with them out)
    // reports later, so it stays outstanding too.
    internal static string OutstandingSql(string member) => $"""
        (EXISTS (SELECT 1 FROM subagent_tasks outstanding_task WHERE outstanding_task.member_id={member}.id
            AND outstanding_task.reported_at IS NULL) OR {PendingWakeMessageSql(member)}
            OR EXISTS (SELECT 1 FROM team_waits outstanding_wait WHERE outstanding_wait.conversation_id={member}.conversation_id
                AND outstanding_wait.on_children))
        """;

    // The team's token budget for its root's current turn is used up (never while the budget is off).
    internal static string OverBudgetSql(string team) => $"""
        ({SubagentSettings.TeamTokenBudgetSql} > 0 AND harness_team_turn_tokens({team}) >= {SubagentSettings.TeamTokenBudgetSql})
        """;

    // What a waiting member waits for: a command of its own that moved or yielded to the background (ForegroundCommands), its own
    // children's reports, or a message (its parent's reply).
    private static string WaitingForSql(string member) => $"""
        (SELECT CASE WHEN NOT waiting.on_children THEN 'reply'
                WHEN EXISTS (SELECT 1 FROM exec_jobs waiting_command WHERE waiting_command.conversation_id=waiting.conversation_id
                    AND waiting_command.moved AND (waiting_command.status IN ('queued','running') OR EXISTS (SELECT 1 FROM conversation_wakes waiting_notice
                        WHERE waiting_notice.kind='exec_job' AND waiting_notice.source_id=waiting_command.id AND waiting_notice.delivered_at IS NULL))) THEN 'command'
                ELSE 'children' END
            FROM team_waits waiting WHERE waiting.conversation_id={member}.conversation_id)
        """;

    // The children of a conversation that wait for a message (their question to it, as a rule): a text[] of handles.
    internal static string WaitingOnSql(string conversation) => $"""
        ARRAY(SELECT waiting_child.handle FROM team_members waiting_child
            JOIN team_waits waiting_wait ON waiting_wait.conversation_id=waiting_child.conversation_id AND NOT waiting_wait.on_children
            WHERE waiting_child.parent_conversation_id={conversation} AND waiting_child.retired_at IS NULL
            ORDER BY waiting_child.created_at,waiting_child.id)
        """;

    /// <summary>
    /// The subagents at work below a conversation, at any depth and nearest first: queued, running or waiting, with the run each
    /// has queued or running.
    /// </summary>
    internal static async Task<IReadOnlyList<(Guid Conversation, Guid? Run)>> WorkingBelowAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid owner, Guid conversation, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            WITH RECURSIVE {CodingStore.SubtreeSql("@conversation")}
            SELECT m.conversation_id,CASE WHEN latest.status IN ('queued','running') THEN latest.id END
            FROM subtree JOIN team_members m ON m.conversation_id=subtree.conversation_id {LatestActivationSql("m")}
            WHERE m.owner_user_id=@owner AND {WorkingSql("m")}
            ORDER BY subtree.depth,m.created_at,m.id;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        var working = new List<(Guid, Guid?)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) working.Add((reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetGuid(1)));
        return working;
    }

    // The member's latest activation, as alias `latest` (LEFT JOIN LATERAL ... ON TRUE).
    private static string LatestActivationSql(string member) => $"""
        LEFT JOIN LATERAL (SELECT t.id,t.settled_at,t.reported_at,t.cleanup_error,t.cancellation_reason,t.summary,
                r.status,r.error,r.started_at,r.completed_at,r.provider_metrics::text AS metrics
            FROM subagent_tasks t JOIN runs r ON r.id=t.id WHERE t.member_id={member}.id
            ORDER BY t.created_at DESC,t.id DESC LIMIT 1) latest ON TRUE
        """;

    // queued, running, waiting, finished, failed, cancelled or retired (docs/execution.md#subagents).
    private static string StateSql(string member) => $"""
        CASE WHEN {member}.retired_at IS NOT NULL THEN 'retired'
            WHEN latest.status='queued' THEN 'queued'
            WHEN latest.status='running' OR (latest.id IS NOT NULL AND latest.settled_at IS NULL AND latest.cleanup_error IS NULL) THEN 'running'
            WHEN latest.cleanup_error IS NOT NULL AND latest.settled_at IS NULL THEN 'failed'
            WHEN {PendingWakeMessageSql(member)} THEN 'queued'
            WHEN EXISTS (SELECT 1 FROM team_waits state_wait WHERE state_wait.conversation_id={member}.conversation_id) THEN 'waiting'
            WHEN latest.id IS NULL OR latest.status='cancelled' OR (latest.status='succeeded' AND latest.cancellation_reason IS NOT NULL) THEN 'cancelled'
            WHEN latest.status='succeeded' THEN 'finished'
            ELSE 'failed' END
        """;

    // At work: in an active state, and not merely ending, as an activation that is over stays `running` until it is settled.
    private static string WorkingSql(string member) => $"""
        ({StateSql(member)} IN ('queued','running','waiting') AND NOT (latest.id IS NOT NULL AND latest.settled_at IS NULL
            AND latest.status NOT IN ('queued','running') AND NOT {PendingWakeMessageSql(member)}
            AND NOT EXISTS (SELECT 1 FROM team_waits working_wait WHERE working_wait.conversation_id={member}.conversation_id)))
        """;

    // Provider tokens of all its activations (runs keep their own totals), and when it last did anything.
    private static string UsageSql(string member) => $"""
        (SELECT COALESCE(sum(usage_run.prompt_tokens),0)::bigint FROM subagent_tasks usage_task JOIN runs usage_run ON usage_run.id=usage_task.id
            WHERE usage_task.member_id={member}.id),
        (SELECT COALESCE(sum(usage_run.completion_tokens),0)::bigint FROM subagent_tasks usage_task JOIN runs usage_run ON usage_run.id=usage_task.id
            WHERE usage_task.member_id={member}.id)
        """;

    internal static string LastActivitySql(string member) => $"""
        GREATEST({member}.created_at, (SELECT max(GREATEST(activity_task.reported_at, activity_run.completed_at, activity_task.created_at))
            FROM subagent_tasks activity_task JOIN runs activity_run ON activity_run.id=activity_task.id
            WHERE activity_task.member_id={member}.id))
        """;

    // A member that may retire now: alive, nothing outstanding or running, no pending wait or message, no notice about to
    // wake it, and no parent git_sync merging from its worktree (SubagentWorktrees). A member retires after its own members:
    // their reports and messages still address its conversation.
    internal static string RetirableSql(string member) => $"""
        {member}.retired_at IS NULL AND NOT {OccupiesSlotSql(member)} AND NOT {OutstandingSql(member)}
            AND NOT EXISTS (SELECT 1 FROM team_waits retire_wait WHERE retire_wait.conversation_id={member}.conversation_id)
            AND NOT {PendingNoticeSql(member)}
            AND NOT EXISTS (SELECT 1 FROM team_members retire_child WHERE retire_child.parent_member_id={member}.id
                AND retire_child.retired_at IS NULL)
            AND NOT {SubagentWorktrees.MergingSql(member)}
        """;

    // A report from one of its children, or the completion of one of its background jobs, that is to wake the member but has
    // not yet (its parent's or team's slots are taken): retiring it now would lose it. A notice a Stop revoked, a report a Stop
    // holds for a turn that its parent may never ask for, an interrupted job's notice (never a wake, unless the job had moved to the background) and the notices of the jobs its own retirement cancels (retirement requested
    // or under way) do not hold it; retirement deletes them.
    private static string PendingNoticeSql(string member) => $"""
        EXISTS (SELECT 1 FROM conversation_wakes wake
            WHERE wake.conversation_id={member}.conversation_id AND wake.owner_user_id={member}.owner_user_id AND wake.delivered_at IS NULL
              AND (wake.kind='subagent' OR (wake.kind='exec_job' AND {member}.retire_requested_at IS NULL AND {member}.retire_deferred_at IS NULL
                  AND NOT EXISTS (SELECT 1 FROM exec_jobs notice_job WHERE notice_job.id=wake.source_id AND notice_job.status='interrupted' AND NOT notice_job.moved)))
              AND {ConversationWakeStore.UnsuppressedWakeSql} AND NOT {ConversationStop.HeldWakeSql})
        """;

    private static string JobsUnsettledSql(string member) => $"""
        EXISTS (SELECT 1 FROM exec_jobs member_job WHERE member_job.conversation_id={member}.conversation_id
            AND member_job.owner_user_id={member}.owner_user_id
            AND (member_job.status IN ('queued','running') OR (member_job.started_at IS NOT NULL AND member_job.process_settled_at IS NULL)))
        """;

    /// <summary>
    /// Inserted with each run the wake scheduler queues in a member's conversation (ConversationWakeStore
    /// .TryQueueDueRunAsync): the activation, under the parent-side run that authorized it. That is the sender of the
    /// newest addressed message in the batch, else (a wait timeout) the run that authorized the member's previous
    /// activation. Parameters: @run_id, @owner_user_id, @conversation_id, @wake_ids.
    /// </summary>
    internal const string InsertActivationSql = """
        INSERT INTO subagent_tasks(id,owner_user_id,parent_conversation_id,parent_run_id,parent_execution_scope_id,
            child_conversation_id,member_id)
        SELECT @run_id,m.owner_user_id,m.parent_conversation_id,authority.id,authority.execution_scope_id,m.conversation_id,m.id
        FROM team_members m
        CROSS JOIN LATERAL (
            SELECT r.id,r.execution_scope_id FROM (
                SELECT d.authority_run_id AS id,1 AS rank,w.created_at FROM conversation_wakes w
                JOIN team_message_deliveries d ON d.id=w.source_id
                WHERE w.id=ANY(@wake_ids) AND w.kind='agent_message'
                UNION ALL
                SELECT t.parent_run_id,2,t.created_at FROM subagent_tasks t WHERE t.member_id=m.id
            ) candidate JOIN runs r ON r.id=candidate.id AND r.conversation_id=m.parent_conversation_id
            ORDER BY candidate.rank,candidate.created_at DESC LIMIT 1) authority
        WHERE m.conversation_id=@conversation_id AND m.owner_user_id=@owner_user_id AND m.retired_at IS NULL;
        """;

    // The team lock: limits, handles, messages, cancellation, retirement and activation admission of one team are decided
    // one at a time. Taken first, before any row of the team: a run, a member or a conversation (the scheduler takes it
    // before the member's conversation row, AdmitActivationAsync). Holders insert rows that key-share the team's runs,
    // members and conversations, so a holder waiting for a row lock that another waiter for this lock held would deadlock.
    internal static async Task LockTeamAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid team,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('harness-team:' || @team::text, 0))",
            connection, transaction);
        command.Parameters.AddWithValue("team", team);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// The lock of the team that a conversation leads or belongs to, before the rows of a command there: after its owner's account
    /// row, which a run's start and a command's route lock first too.
    /// </summary>
    internal static async Task LockTeamOfAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid conversation,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT 1 FROM users WHERE id=@owner FOR NO KEY UPDATE;
            SELECT COALESCE((SELECT team_conversation_id FROM team_members WHERE conversation_id=@conversation AND owner_user_id=@owner),@conversation);
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        Guid team;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            await reader.NextResultAsync(token);
            await reader.ReadAsync(token);
            team = reader.GetGuid(0);
        }
        await LockTeamAsync(connection, transaction, team, token);
    }

    /// <summary>The conversations whose subagent list shows one of these: each one's parent and its team's main conversation.</summary>
    internal static async Task<IReadOnlyList<Guid>> ListedInAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        Guid[] conversations, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT ARRAY(SELECT parent_conversation_id FROM team_members WHERE conversation_id=ANY(@conversations) AND owner_user_id=@owner
                UNION SELECT team_conversation_id FROM team_members WHERE conversation_id=ANY(@conversations) AND owner_user_id=@owner);
            """, connection, transaction);
        command.Parameters.AddWithValue("conversations", conversations);
        command.Parameters.AddWithValue("owner", owner);
        return (Guid[])(await command.ExecuteScalarAsync(token))!;
    }

    /// <summary>
    /// The team locks of a deletion (a conversation, an agent's conversations, an account's), taken before any of its row
    /// locks: its cascade deletes the members, runs and wakes of these teams, which every team writer locks or key-shares
    /// under the team lock. Several are taken in one order (Guid order), so two deletions never wait on each other's.
    /// </summary>
    internal static async Task LockTeamsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IEnumerable<Guid> teams,
        CancellationToken token)
    {
        foreach (var team in teams.Distinct().Order()) await LockTeamAsync(connection, transaction, team, token);
    }

    /// <summary>
    /// The teams with a live member that deleting <paramref name="conversations"/> (and every conversation of
    /// <paramref name="agent"/>) reaches: those led by one of them, or with a member whose own or parent conversation is one. A team whose members are all retired has no writer
    /// that holds a row the cascade deletes while it waits for the deletion (a merge claim updates one coding row and
    /// commits; parking locks a branch row, which no conversation cascade reaches), and a new live member needs a run.
    /// </summary>
    internal static async Task<IReadOnlyList<Guid>> TeamsReachedAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid[] conversations, CancellationToken token, Guid? agent = null)
    {
        await using var command = new NpgsqlCommand("""
            WITH deleted AS (
                SELECT unnest(@conversations::uuid[]) AS id
                UNION SELECT id FROM conversations WHERE agent_id=@agent AND owner_user_id=@owner)
            SELECT DISTINCT reached.team_conversation_id FROM team_members reached
            WHERE reached.owner_user_id=@owner
              AND (reached.team_conversation_id IN (SELECT id FROM deleted) OR reached.conversation_id IN (SELECT id FROM deleted)
                OR reached.parent_conversation_id IN (SELECT id FROM deleted))
              AND EXISTS(SELECT 1 FROM team_members live WHERE live.team_conversation_id=reached.team_conversation_id
                AND live.owner_user_id=@owner AND live.retired_at IS NULL);
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversations", conversations);
        command.Parameters.Add(new NpgsqlParameter("agent", NpgsqlDbType.Uuid) { Value = (object?)agent ?? DBNull.Value });
        var teams = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) teams.Add(reader.GetGuid(0));
        return teams;
    }

    /// <summary>True while a subagent below the conversation, at any depth (one that waits for its own subagents is itself
    /// settled), has an activation that is not settled (or not reported, when that counts) or an unsettled background command.</summary>
    internal static string UnfinishedBelowSql(string conversation, bool reports) => $"""
        EXISTS (WITH RECURSIVE {CodingStore.SubtreeSql(conversation)}
            SELECT 1 FROM subtree WHERE EXISTS (SELECT 1 FROM subagent_tasks task
                    WHERE task.child_conversation_id=subtree.conversation_id
                        AND (task.settled_at IS NULL{(reports ? " OR task.reported_at IS NULL" : "")}))
                OR EXISTS (SELECT 1 FROM exec_jobs execution WHERE execution.conversation_id=subtree.conversation_id
                    AND (execution.status IN ('queued','running')
                        OR (execution.started_at IS NOT NULL AND execution.process_settled_at IS NULL))))
        """;

    /// <summary>
    /// For a run about to be queued in <paramref name="conversation"/>: false when it is a member's conversation whose
    /// parent has no free active-children slot or whose team has no free active-members slot (the start waits; a settling
    /// activation signals the scheduler), or whose team's root conversation is rewound or claimed for git work. Takes the
    /// team lock, so concurrent admissions cannot exceed either limit, then key-shares the root's row, which a rewind's idle
    /// check locks: that check sees this activation, or this one its claim. True for any other conversation.
    /// </summary>
    internal static async Task<bool> AdmitActivationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid conversation, CancellationToken token)
    {
        Guid team;
        await using (var member = new NpgsqlCommand(
            "SELECT team_conversation_id,retired_at IS NOT NULL FROM team_members WHERE conversation_id=@conversation AND owner_user_id=@owner",
            connection, transaction))
        {
            member.Parameters.AddWithValue("conversation", conversation);
            member.Parameters.AddWithValue("owner", owner);
            await using var reader = await member.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return true;
            if (reader.GetBoolean(1)) return false; // A retired member never runs again.
            team = reader.GetGuid(0);
        }
        await LockTeamAsync(connection, transaction, team, token);
        await using var slots = new NpgsqlCommand($"""
            SELECT 1 FROM conversations WHERE id=@team AND owner_user_id=@owner FOR KEY SHARE;
            SELECT NOT {CodingStore.PendingRewindSql("self.team_conversation_id")}
                AND (SELECT count(*) FROM team_members sibling
                    WHERE sibling.parent_conversation_id=self.parent_conversation_id AND sibling.owner_user_id=@owner
                      AND sibling.retired_at IS NULL AND {OccupiesSlotSql("sibling")}) < {SubagentSettings.ActiveChildrenSql}
                AND (SELECT count(*) FROM team_members mate
                    WHERE mate.team_conversation_id=self.team_conversation_id AND mate.owner_user_id=@owner
                      AND mate.retired_at IS NULL AND {OccupiesSlotSql("mate")}) < {SubagentSettings.TeamActiveSql}
            -- Rechecked under the lock: a retirement decides under it too.
            FROM team_members self WHERE self.conversation_id=@conversation AND self.owner_user_id=@owner AND self.retired_at IS NULL;
            """, connection, transaction);
        slots.Parameters.AddWithValue("conversation", conversation);
        slots.Parameters.AddWithValue("owner", owner);
        slots.Parameters.AddWithValue("team", team);
        await using var admitted = await slots.ExecuteReaderAsync(token);
        await admitted.NextResultAsync(token);
        return await admitted.ReadAsync(token) && admitted.GetBoolean(0);
    }

    /// <summary>
    /// The team's room under the user's number of subagents (<see cref="SubagentNumber"/>): its subagents at work, at any depth.
    /// One left waiting, or with a message that starts nothing, once the work above it was revoked, or whose message a Stop holds,
    /// is not: nothing starts it again but new work.
    /// </summary>
    private static async Task<SubagentNumber.Room> RoomAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid team,
        CancellationToken token)
    {
        var number = await SubagentNumber.ReadAsync(connection, transaction, team, token);
        var working = new List<string>();
        if (number == SubagentNumber.Automatic) return new(number, working);
        await using var command = new NpgsqlCommand($"""
            SELECT m.handle FROM team_members m {LatestActivationSql("m")}
            WHERE m.team_conversation_id=@team AND m.retired_at IS NULL AND (latest.status='queued' OR {StateSql("m")}='running'
                OR EXISTS (SELECT 1 FROM team_waits wait WHERE wait.conversation_id=m.conversation_id AND harness_activation_live(wait.run_id))
                OR EXISTS (SELECT 1 FROM conversation_wakes wake JOIN team_message_deliveries delivery ON delivery.id=wake.source_id
                    WHERE wake.conversation_id=m.conversation_id AND wake.kind='agent_message' AND wake.delivered_at IS NULL
                      AND delivery.wake AND {ConversationWakeStore.UnsuppressedWakeSql} AND NOT {ConversationStop.HeldWakeSql}))
            ORDER BY m.created_at,m.id;
            """, connection, transaction);
        command.Parameters.AddWithValue("team", team);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) working.Add(reader.GetString(0));
        return new(number, working);
    }

    /// <summary>
    /// Refuses a create that the user's number does not allow, before any work for it (an isolated subagent's worktree snapshot).
    /// <see cref="CreateAsync"/> decides under the team lock.
    /// </summary>
    internal async Task CheckRoomAsync(RunWorker.RunClaim parent, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, parent.OwnerUserId, token);
        await using var team = new NpgsqlCommand(
            "SELECT COALESCE((SELECT team_conversation_id FROM team_members WHERE conversation_id=@conversation),@conversation)",
            ownerDb.Connection, ownerDb.Transaction);
        team.Parameters.AddWithValue("conversation", parent.ConversationId);
        var room = await RoomAsync(ownerDb.Connection, ownerDb.Transaction, (Guid)(await team.ExecuteScalarAsync(token))!, token);
        if (!room.TryTake()) throw new InvalidOperationException(room.Refusal);
    }

    // ---- subagent create ----

    /// <param name="fork">For <c>isolation: worktree</c>: the parent worktree's snapshot the member's branch starts at
    /// (CodingService.ForkForSubagentAsync, taken before this transaction because git work holds no database lock).</param>
    internal async Task<string> CreateAsync(RunWorker.RunClaim parent, Guid toolId, SubagentTools.Arguments arguments,
        IReadOnlyList<string>? reasoningEfforts, CancellationToken token, CodingService.SubagentFork? fork = null)
    {
        if ((arguments.Isolation == SubagentWorktrees.Worktree) != (fork is not null))
            throw new InvalidOperationException("isolation worktree needs the coding conversation's worktree; nothing was created.");
        string? effort = null;
        if (arguments.ReasoningEffort is { } requested)
        {
            effort = reasoningEfforts?.FirstOrDefault(value => string.Equals(value, requested, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException(reasoningEfforts is null or { Count: 0 }
                    ? "This provider advertises no reasoning efforts; omit reasoning_effort."
                    : $"reasoning_effort must be one of: {string.Join(", ", reasoningEfforts)}. Nothing was created.");
        }
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var self = await LockSelfAsync(connection, transaction, parent, token, delegating: true);
        var team = self.Team;
        var settings = await SubagentSettings.ReadAsync(connection, transaction, token);
        // The limit as it is now (an administrator may have lowered it since this member was created).
        var depth = self.Depth + 1;
        if (depth > settings.MaxDepth)
            throw new InvalidOperationException($"Nesting limit reached: the maximum depth is {settings.MaxDepth}, so a subagent at depth " +
                $"{self.Depth} cannot delegate. Do the work yourself or ask your parent with team send. Nothing was created.");
        long created, members, occupied, teamOccupied, used;
        await using (var counts = new NpgsqlCommand($"""
            SELECT (SELECT count(*) FROM team_members m JOIN tool_executions creation ON creation.id=m.creation_tool_id
                    WHERE m.parent_conversation_id=@conversation AND creation.run_id=@run),
                (SELECT count(*) FROM team_members WHERE team_conversation_id=@team),
                (SELECT count(*) FROM team_members m WHERE m.parent_conversation_id=@conversation AND m.retired_at IS NULL
                    AND {OccupiesSlotSql("m")}),
                (SELECT count(*) FROM team_members m WHERE m.team_conversation_id=@team AND m.retired_at IS NULL AND {OccupiesSlotSql("m")}),
                CASE WHEN {SubagentSettings.TeamTokenBudgetSql} > 0 THEN harness_team_turn_tokens(@team) ELSE 0 END;
            """, connection, transaction))
        {
            AddParent(counts, parent);
            counts.Parameters.AddWithValue("team", team);
            await using var reader = await counts.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            (created, members, occupied, teamOccupied, used) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
                reader.GetInt64(3), reader.GetInt64(4));
        }
        // A second member for a task one is still on (the same title and task, created by this agent, not yet reported):
        // refused, so a model repeating a create it already made does not fork the same work again.
        await using (var duplicate = new NpgsqlCommand($$"""
            SELECT m.handle FROM team_members m
            WHERE m.parent_conversation_id=@conversation AND m.owner_user_id=@owner AND m.retired_at IS NULL AND m.title=@title
              AND EXISTS (SELECT 1 FROM team_message_deliveries task_delivery
                  JOIN team_messages task ON task.id=task_delivery.message_id AND task.kind='task'
                  WHERE task_delivery.recipient_conversation_id=m.conversation_id AND task.body=@prompt)
              AND {{OutstandingSql("m")}}
            ORDER BY m.created_at,m.id LIMIT 1;
            """, connection, transaction))
        {
            AddParent(duplicate, parent);
            duplicate.Parameters.AddWithValue("title", arguments.Title!);
            duplicate.Parameters.AddWithValue("prompt", arguments.Prompt!);
            if (await duplicate.ExecuteScalarAsync(token) is string existing)
                throw new InvalidOperationException($"{existing} already has this title and task and is still on it; nothing was created. " +
                    $"Wait for its report (subagent wait), or send it more with subagent send to {existing}.");
        }
        // After the duplicate check: a create the model repeats while that subagent works is told so.
        var room = await RoomAsync(connection, transaction, team, token);
        if (!room.TryTake()) throw new InvalidOperationException(room.Refusal);
        if (created >= settings.CreationsPerRun)
            throw new InvalidOperationException($"Delegation limit reached: at most {settings.CreationsPerRun} subagents per parent run. " +
                "Continue existing members with subagent send instead.");
        if (settings.TeamTokenBudget > 0 && used >= settings.TeamTokenBudget)
            throw new InvalidOperationException(BudgetExhausted(used, settings.TeamTokenBudget) + " Nothing was created.");
        var handle = await UnusedHandleAsync(connection, transaction, team, arguments.Title!, members + 1, token);
        var member = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await using (var command = new NpgsqlCommand("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model,reasoning_effort)
                SELECT @conversation,@owner,c.agent_id,@conversation_title,r.provider_id,r.provider_model,COALESCE(@effort,r.provider_reasoning_effort)
                FROM conversations c JOIN runs r ON r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=c.id
                WHERE c.id=@parent_conversation AND c.owner_user_id=@owner;
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,parent_member_id,depth,delegates,
                conversation_id,handle,title,reasoning_effort,creation_tool_id,isolation)
                VALUES(@member,@owner,@team,@parent_conversation,@parent_member,@depth,@delegates,@conversation,@handle,@title,@effort,@tool,
                    @isolation);
            INSERT INTO team_messages(id,owner_user_id,team_conversation_id,sender_conversation_id,kind,body)
                VALUES(@message,@owner,@team,@parent_conversation,'task',@prompt);
            INSERT INTO team_message_deliveries(id,owner_user_id,message_id,recipient_conversation_id,authority_run_id,wake)
                VALUES(@delivery,@owner,@message,@conversation,@run,TRUE);
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at)
                SELECT gen_random_uuid(),@owner,@conversation,s.id,'agent_message',@delivery,@prompt,clock_timestamp()
                FROM execution_scopes s WHERE s.conversation_id=@conversation AND s.owner_user_id=@owner AND s.kind='ordinary';
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("owner", parent.OwnerUserId);
            command.Parameters.AddWithValue("run", parent.Id);
            command.Parameters.AddWithValue("parent_conversation", parent.ConversationId);
            command.Parameters.AddWithValue("team", team);
            command.Parameters.AddWithValue("parent_member", NpgsqlDbType.Uuid, (object?)self.Member ?? DBNull.Value);
            command.Parameters.AddWithValue("depth", (short)depth);
            // With at most one at work a subagent has no room for its own, so it is not told that it may create any.
            command.Parameters.AddWithValue("delegates", depth < settings.MaxDepth && room.Number is SubagentNumber.Automatic or > 1);
            command.Parameters.AddWithValue("member", member);
            command.Parameters.AddWithValue("handle", handle);
            command.Parameters.AddWithValue("title", arguments.Title!);
            command.Parameters.AddWithValue("conversation_title", "[Subagent] " + arguments.Title);
            command.Parameters.AddWithValue("effort", NpgsqlDbType.Text, (object?)effort ?? DBNull.Value);
            command.Parameters.AddWithValue("tool", toolId);
            command.Parameters.AddWithValue("message", Guid.NewGuid());
            command.Parameters.AddWithValue("delivery", Guid.NewGuid());
            command.Parameters.AddWithValue("prompt", arguments.Prompt!);
            command.Parameters.AddWithValue("isolation", fork is null ? SubagentWorktrees.Shared : SubagentWorktrees.Worktree);
            await command.ExecuteNonQueryAsync(token);
        }
        string? branch = null;
        if (fork is not null)
        {
            // Its own coding conversation: branch harness/sub/<stem>/<handle> at the fork, worktree created before its first run.
            branch = SubagentWorktrees.MemberBranchName(fork.SourceBranch, handle);
            await using var agent = new NpgsqlCommand("SELECT agent_id FROM conversations WHERE id=@conversation", connection, transaction);
            agent.Parameters.AddWithValue("conversation", conversation);
            if (await agent.ExecuteScalarAsync(token) is not Guid agentId
                || !await CodingStore.TryInsertCodingRowsAsync(connection, transaction, parent.OwnerUserId, fork.ProjectId, conversation,
                    agentId, arguments.Title!, fork.Commit, null, token, branch, fork.SourceConversationId))
                throw new InvalidOperationException("The project is not ready for an isolated subagent; nothing was created.");
        }
        var (part, note) = await TaskLedgerStore.AssignAsync(connection, transaction, parent, toolId, arguments.Part, arguments.Title, [handle], token);
        var content = JsonSerializer.Serialize(new
        {
            handle,
            part,
            state = SubagentSettings.Allows(settings.ActiveChildrenPerAgent, occupied) && SubagentSettings.Allows(settings.ActiveMembersPerTeam, teamOccupied) ? "starting" : "queued",
            branch,
            note
        }, ModelInputJson.EscapedWithoutNulls);
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        conversationWake.Signal();
        wake?.Signal();
        NotifyTeam(parent.OwnerUserId, parent.ConversationId, team);
        return content;
    }

    /// <summary>
    /// The calling agent's place in its team: the team (its own conversation for a root), its member row and depth (0 for
    /// a root), its handle, its parent conversation, and the parent-side run that authorized this activation (the authority
    /// of what it sends upward and sideways) with that run's scope and channel origin.
    /// </summary>
    private sealed record TeamSelf(Guid Team, Guid? Member, int Depth, string? Handle, Guid? ParentConversation,
        Guid? AuthorityRun, Guid? AuthorityScope, Guid? ParentChannelOrigin);

    private static async Task<TeamSelf> ReadSelfAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim caller, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT m.team_conversation_id,m.id,m.depth,m.handle,m.parent_conversation_id,t.parent_run_id,t.parent_execution_scope_id,
                p.channel_origin_event_id
            FROM team_members m LEFT JOIN subagent_tasks t ON t.id=@run AND t.member_id=m.id
            LEFT JOIN runs p ON p.id=t.parent_run_id
            WHERE m.conversation_id=@conversation AND m.owner_user_id=@owner;
            """, connection, transaction);
        AddParent(command, caller);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return new(caller.ConversationId, null, 0, null, null, null, null, null);
        return new(reader.GetGuid(0), reader.GetGuid(1), reader.GetInt16(2), reader.GetString(3), reader.GetGuid(4),
            reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetGuid(6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7));
    }

    // A team control's locks, in the team lock order: the caller's team (read unlocked: it never changes), then the caller's
    // run (LockParentAsync).
    private static async Task<TeamSelf> LockSelfAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim caller, CancellationToken token, bool delegating = false)
    {
        var self = await ReadSelfAsync(connection, transaction, caller, token);
        await LockTeamAsync(connection, transaction, self.Team, token);
        await LockParentAsync(connection, transaction, caller, token, delegating);
        return self;
    }

    // team send to a member while the budget is used up (per recipient, in not_sent).
    internal const string BudgetNotSent = "the team's token budget for this turn is used up: it cannot run before the main conversation's next turn";

    internal static string BudgetExhausted(long used, long budget) =>
        $"The team's token budget for this turn is used up ({Compact(used)} of {Compact(budget)} tokens).";

    // The caller's own stream, and its team root's (the team tree and Team tab live there).
    private void NotifyTeam(Guid owner, Guid conversation, Guid team)
    {
        broadcaster.NotifyDurableStateChanged(owner, conversation);
        if (team != conversation) broadcaster.NotifyDurableStateChanged(owner, team);
    }

    private static async Task<string> UnusedHandleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid team,
        string title, long number, CancellationToken token)
    {
        for (; ; number++)
        {
            var handle = SubagentTools.HandleFor(title, (int)number);
            await using var taken = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM team_members WHERE team_conversation_id=@team AND handle=@handle)",
                connection, transaction);
            taken.Parameters.AddWithValue("team", team);
            taken.Parameters.AddWithValue("handle", handle);
            if (await taken.ExecuteScalarAsync(token) is not true) return handle;
        }
    }

    /// <summary>The ledger tool (<see cref="TaskLedgerStore.ApplyAsync"/>), under the lock its subagent calls take.</summary>
    internal async Task<string> LedgerAsync(RunWorker.RunClaim lead, Guid toolId, TaskLedgerTool.Arguments arguments, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, lead.OwnerUserId, token);
        await LockSelfAsync(ownerDb.Connection, ownerDb.Transaction, lead, token);
        if (await TaskLedgerStore.FormAsync(ownerDb.Connection, ownerDb.Transaction, lead, token) is var form && form == TaskLedgerStore.Form.None)
            throw new InvalidOperationException("This conversation has no task ledger. Nothing was changed.");
        var content = await TaskLedgerStore.ApplyAsync(ownerDb.Connection, ownerDb.Transaction, lead, toolId, arguments, form, token);
        await CompleteToolAsync(ownerDb.Connection, ownerDb.Transaction, lead, toolId, content, token);
        await ownerDb.Transaction.CommitAsync(token);
        broadcaster.NotifyDurableStateChanged(lead.OwnerUserId, lead.ConversationId);
        return content;
    }

    // ---- subagent status ----

    internal sealed record MemberStatus(Guid Id, string Handle, string Title, string State, long PromptTokens,
        long CompletionTokens, DateTime LastActivity, MemberReport? Report, string? Error,
        string? Branch = null, string? Unmerged = null, string? BranchStatus = null, string? Parent = null);

    /// <summary>A member's latest report as its parent gets it. Pending: this result can be its delivery.</summary>
    internal sealed record MemberReport(string Content, Guid? Pending, bool Delivered, int[]? PartEnds);

    internal async Task<string> StatusAsync(RunWorker.RunClaim parent, Guid toolId, IReadOnlyList<string>? handles,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockParentAsync(connection, transaction, parent, token);
        var settings = await SubagentSettings.ReadAsync(connection, transaction, token);
        var items = new List<MemberStatus>();
        // handle#n names part n of that member's report.
        var parts = handles?.Where(handle => handle.Contains('#')).ToArray() ?? [];
        var members = handles?.Select(handle => handle.Split('#')[0]).Distinct(StringComparer.Ordinal).ToArray();
        // A listing shows the caller's own members; a named handle may also be one of theirs, at any depth below the caller
        // (handles are unique in the team). Only the caller's own members' reports are delivered by status.
        await using (var command = new NpgsqlCommand($"""
            WITH RECURSIVE below(id,level) AS (
                SELECT m.id,1 FROM team_members m WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@conversation
                UNION ALL
                SELECT m.id,below.level+1 FROM team_members m JOIN below ON m.parent_member_id=below.id
                WHERE @handles::text[] IS NOT NULL AND below.level < 8)
            SELECT m.id,m.handle,m.title,{StateSql("m")},{UsageSql("m")},{LastActivitySql("m")},
                report.content,
                CASE WHEN latest.settled_at IS NOT NULL THEN COALESCE(latest.cancellation_reason,latest.error)
                    ELSE COALESCE(latest.cleanup_error,latest.cancellation_reason,latest.error) END,
                report.pending,
                member_branch.branch_name,member_branch.unmerged::text,member_branch.status,
                CASE WHEN m.parent_conversation_id<>@conversation
                    THEN (SELECT nested_parent.handle FROM team_members nested_parent WHERE nested_parent.id=m.parent_member_id) END,
                report.delivered,report.part_ends
            FROM team_members m {LatestActivationSql("m")} {SubagentWorktrees.BranchJoinSql("m")}
            -- The latest report as delivered (with its job hand-off), else its retained summary.
            LEFT JOIN LATERAL (SELECT COALESCE(w.content,t.summary) AS content,w.part_ends,(w.delivered_at IS NOT NULL OR w.id IS NULL) AS delivered,
                    CASE WHEN w.conversation_id=@conversation AND w.delivered_at IS NULL AND w.steering_run_id IS NULL THEN w.id END AS pending
                FROM subagent_tasks t LEFT JOIN conversation_wakes w ON w.kind='subagent' AND w.source_id=t.id
                WHERE t.member_id=m.id AND t.reported_at IS NOT NULL AND (w.id IS NOT NULL OR t.summary IS NOT NULL)
                ORDER BY t.created_at DESC,t.id DESC LIMIT 1) report ON TRUE
            WHERE m.owner_user_id=@owner AND m.id IN (SELECT id FROM below)
              AND (CASE WHEN @handles::text[] IS NULL THEN m.retired_at IS NULL ELSE m.handle=ANY(@handles) END)
            ORDER BY (m.retired_at IS NULL) DESC,{OccupiesSlotSql("m")} DESC,m.created_at DESC,m.id DESC LIMIT {MaximumStatusItems};
            """, connection, transaction))
        {
            AddParent(command, parent);
            command.Parameters.AddWithValue("handles", NpgsqlDbType.Array | NpgsqlDbType.Text, (object?)members ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4),
                    reader.GetInt64(5), reader.GetDateTime(6),
                    reader.IsDBNull(7) ? null : new(reader.GetString(7), reader.IsDBNull(9) ? null : reader.GetGuid(9), reader.GetBoolean(14),
                        reader.IsDBNull(15) ? null : reader.GetFieldValue<int[]>(15)),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12), reader.IsDBNull(13) ? null : reader.GetString(13)));
        }
        // A listing delivers a report not yet delivered (and that wake then wakes nobody); a named member's latest report is
        // always included. A result holds whole reports up to one page of text: a longer one is described, arrives by itself
        // (LongWakes) and can be read again in parts. Wake operations lock the run before its wakes; the parent run is locked
        // above, so observation and tool persistence are indivisible.
        var room = LongWakes.PageCharacters;
        var observed = new List<Guid>();
        string? ReportOf(MemberStatus item)
        {
            if (item.Report is not { } report || report.Pending is null && handles is null) return null;
            if (report.PartEnds is null && report.Content.Length <= room)
            {
                room -= report.Content.Length;
                if (report.Pending is { } pending) observed.Add(pending);
                return report.Content;
            }
            return $"{report.Content.Length} characters, not shown here. " + (report.Delivered
                ? $"You received it. To read it again, name its parts in handles: {item.Handle}#1 to {item.Handle}#{LongWakes.Pages(report.Content, report.PartEnds, true).Count}."
                : "It arrives by itself when there is room for it, at the latest after your turn.");
        }
        Dictionary<string, object?> PartOf(string address)
        {
            var (handle, number) = (address.Split('#')[0], int.Parse(address.Split('#')[1], System.Globalization.CultureInfo.InvariantCulture));
            var report = items.FirstOrDefault(item => item.Handle == handle)?.Report;
            var pages = report is null ? [] : LongWakes.Pages(report.Content, report.PartEnds, report.Delivered);
            var text = number <= pages.Count ? report!.Content[pages[number - 1]] : null;
            if (text is not null && text.Length > room && room < LongWakes.PageCharacters)
                text = "Not shown: name fewer parts in one call.";
            else if (text is not null) room = Math.Max(0, room - text.Length);
            return new()
            {
                ["handle"] = address,
                ["report"] = text ?? (report is { Delivered: false, PartEnds: not null } ? "This part has not arrived yet; it arrives by itself."
                    : pages.Count == 0 ? "This subagent has no report." : $"The report has {pages.Count} parts.")
            };
        }
        var named = items.Where(item => handles?.Contains(item.Handle, StringComparer.Ordinal) != false).ToArray();
        var reports = named.ToDictionary(item => item.Id, ReportOf);
        var shownParts = parts.Select(PartOf).ToArray();
        if (observed.Count > 0)
        {
            await using var command = new NpgsqlCommand("""
                WITH locked AS MATERIALIZED (
                    SELECT id FROM conversation_wakes WHERE id=ANY(@ids) ORDER BY wake_at, created_at, id FOR UPDATE)
                UPDATE conversation_wakes SET delivered_at=clock_timestamp(),delivery_kind='observed',delivered_run_id=@run
                WHERE id=ANY(ARRAY(SELECT id FROM locked)) AND delivered_at IS NULL AND steering_run_id IS NULL;
                """, connection, transaction);
            command.Parameters.AddWithValue("ids", observed.ToArray());
            command.Parameters.AddWithValue("run", parent.Id);
            if (await command.ExecuteNonQueryAsync(token) != observed.Count)
                throw new InvalidOperationException("Subagent report delivery changed while recording status.");
        }
        var now = DateTime.UtcNow;
        var listed = named.Select(item => new Dictionary<string, object?>
        {
            ["handle"] = item.Handle,
            // A member of one of the caller's members: its parent manages it (cancel and retire take the caller's own).
            ["parent"] = item.Parent,
            ["state"] = item.State,
            ["title"] = item.Title,
            ["tokens"] = TokenPair(item.PromptTokens, item.CompletionTokens),
            ["retires_in_min"] = item.State is "finished" or "failed" or "cancelled"
                ? Math.Max(0, (int)Math.Ceiling((item.LastActivity.AddMinutes(settings.RetirementMinutes) - now).TotalMinutes)) : null,
            ["error"] = item.Error,
            ["report"] = reports[item.Id],
            // An isolated member: its branch, and its work not yet in yours (or parked/deleted once it retired).
            ["branch"] = item.Branch,
            ["unmerged"] = item.Branch is null ? null : item.BranchStatus is "abandoned" ? "branch deleted"
                : SubagentWorktrees.Unmerged.Parse(item.Unmerged)?.Describe() is { } work
                    ? item.BranchStatus == "parked" ? work + " (branch parked)" : work : "none",
        }.Where(entry => entry.Value is not null).ToDictionary());
        var missing = handles?.Where(handle => !handle.Contains('#') && items.All(item => item.Handle != handle))
            .Select(handle => new Dictionary<string, object?> { ["handle"] = handle, ["state"] = "unknown" }).ToArray() ?? [];
        if (missing.Length > 0 && await ConversationBranchNote.IsBranchAsync(connection, transaction, parent.OwnerUserId, parent.ConversationId, token))
            foreach (var item in missing) item["note"] = ConversationBranchNote.Unknown;
        // The provider tokens of every member below this agent, nested ones and retired ones included: the whole team for
        // its root, the agent's own sub-team for a member (the agent's own runs are its own context).
        string teamTokens;
        await using (var team = new NpgsqlCommand("""
            WITH RECURSIVE below(id,level) AS (
                SELECT m.id,1 FROM team_members m WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@conversation
                UNION ALL
                SELECT m.id,below.level+1 FROM team_members m JOIN below ON m.parent_member_id=below.id WHERE below.level < 8)
            SELECT COALESCE(sum(r.prompt_tokens),0)::bigint,COALESCE(sum(r.completion_tokens),0)::bigint
            FROM below JOIN subagent_tasks t ON t.member_id=below.id JOIN runs r ON r.id=t.id;
            """, connection, transaction))
        {
            AddParent(team, parent);
            await using var reader = await team.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            teamTokens = TokenPair(reader.GetInt64(0), reader.GetInt64(1));
        }
        // A report's part is shown as it was written, not with every quote and accent escaped.
        var content = ModelInputJson.Serialize(new { members = listed.Concat(shownParts).Concat(missing), team_tokens = teamTokens });
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        return content;
    }

    internal static string TokenPair(long input, long output) => $"{Compact(input)} in/{Compact(output)} out";

    private static string Compact(long value) => value < 1_000 ? value.ToString(CultureInfo.InvariantCulture)
        : value < 1_000_000 ? (value / 1_000d).ToString("0.#", CultureInfo.InvariantCulture) + "k"
        : (value / 1_000_000d).ToString("0.##", CultureInfo.InvariantCulture) + "M";

    // ---- subagent cancel and retire ----

    internal async Task<string> CancelAsync(RunWorker.RunClaim parent, Guid toolId, IReadOnlyList<string> handles,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var self = await LockSelfAsync(connection, transaction, parent, token);
        var results = new Dictionary<string, string>();
        var cancelledRuns = new List<Guid>();
        var stoppedConversations = new List<Guid>();
        var cancelledCommands = new List<(Guid Conversation, Guid Job)>();
        var locked = await LockMembersAsync(connection, transaction, parent, handles, token);
        // Cancelling a member cancels its whole subtree (each activation ends silently: its parent asked for the end).
        var subtrees = await LockSubtreesAsync(connection, transaction, parent.OwnerUserId,
            locked.Where(item => item.Member is { Retired: false }).Select(item => item.Member!.Id).ToArray(), token);
        foreach (var (handle, member) in locked)
        {
            if (member is not { } found) { results[handle] = "unknown"; continue; }
            if (found.Retired) { results[handle] = "retired"; continue; }
            var stopped = await StopMemberAsync(connection, transaction, parent.OwnerUserId, found, token);
            if (stopped.Run is { } run) cancelledRuns.Add(run);
            if (stopped.Changed) stoppedConversations.Add(found.ConversationId);
            cancelledCommands.AddRange(stopped.Commands.Select(command => (found.ConversationId, command)));
            var below = 0;
            foreach (var descendant in subtrees.GetValueOrDefault(found.Id, []))
            {
                var stoppedBelow = await StopMemberAsync(connection, transaction, parent.OwnerUserId, descendant, token);
                if (stoppedBelow.Run is { } belowRun) cancelledRuns.Add(belowRun);
                cancelledCommands.AddRange(stoppedBelow.Commands.Select(command => (descendant.ConversationId, command)));
                if (!stoppedBelow.Changed) continue;
                stoppedConversations.Add(descendant.ConversationId);
                below++;
            }
            results[handle] = (stopped.Changed ? "cancelled" : "not_active") + (below == 0 ? "" : $", with {below} of its subagents");
        }
        var content = JsonSerializer.Serialize(results);
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        foreach (var run in cancelledRuns) cancellation.Cancel(run);
        // A member's own page: no run worker reports the end of a run that was queued or inside a tool.
        foreach (var conversation in stoppedConversations) broadcaster.NotifyDurableStateChanged(parent.OwnerUserId, conversation);
        await CancelJobsAsync(parent.OwnerUserId, cancelledCommands, token);
        wake?.Signal();
        NotifyTeam(parent.OwnerUserId, parent.ConversationId, self.Team);
        return content;
    }

    internal async Task<string> RetireAsync(RunWorker.RunClaim parent, Guid toolId, IReadOnlyList<string> handles,
        CancellationToken token, bool discardUnmerged = false)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var self = await LockSelfAsync(connection, transaction, parent, token);
        var results = new Dictionary<string, string>();
        var cancelJobs = new List<(Guid Conversation, Guid Job)>();
        var retiredConversations = new List<Guid>();
        var locked = await LockMembersAsync(connection, transaction, parent, handles, token);
        var subtrees = await LockSubtreesAsync(connection, transaction, parent.OwnerUserId,
            locked.Where(item => item.Member is { Retired: false }).Select(item => item.Member!.Id).ToArray(), token);
        foreach (var (handle, member) in locked)
        {
            if (member is not { } found) { results[handle] = "unknown"; continue; }
            if (found.Retired) { results[handle] = "retired"; continue; }
            var below = subtrees.GetValueOrDefault(found.Id, []);
            if (found.Running || below.Any(descendant => descendant.Running))
            {
                results[handle] = found.Running ? "running: cancel it first, or wait for its report"
                    : "one of its subagents is running: cancel it first, or wait for its report";
                continue;
            }
            // An isolated member's unmerged work, or that of a member it created, is never discarded by accident.
            string? refusal = null;
            foreach (var candidate in below.Append(found))
                refusal ??= await SubagentWorktrees.RetireRefusalAsync(connection, transaction, candidate.Id, discardUnmerged, token);
            if (refusal is not null)
            {
                results[handle] = refusal;
                continue;
            }
            // A member retires with its subtree, deepest first; a waiting member's wait and a queued member's pending
            // messages end with it. Its background jobs are cancelled once this commits; it retires when they have settled.
            var deferred = false;
            foreach (var descendant in below.AsEnumerable().Reverse().Append(found))
            {
                await StopMemberAsync(connection, transaction, parent.OwnerUserId, descendant, token);
                var retirement = await RetireMemberAsync(connection, transaction, parent.OwnerUserId, descendant.Id, descendant.ConversationId,
                    requested: true, token);
                if (retirement.Retired)
                {
                    await SubagentWorktrees.SettleRetiredAsync(connection, transaction, descendant.Id, token);
                    retiredConversations.Add(descendant.ConversationId);
                }
                else deferred = true;
                cancelJobs.AddRange(retirement.Jobs.Select(job => (descendant.ConversationId, job)));
            }
            results[handle] = deferred ? "retiring once its background jobs are cancelled" : "retired";
        }
        var content = JsonSerializer.Serialize(results);
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        await CancelJobsAsync(parent.OwnerUserId, cancelJobs, token);
        wake?.Signal();
        NotifyTeam(parent.OwnerUserId, parent.ConversationId, self.Team);
        await CloseRetiredBrowsersAsync(parent.OwnerUserId, retiredConversations, token);
        return content;
    }

    // A retiring member's background jobs, or the moved commands of a cancelled one, cancelled through the job store's own path (process signal, cancelled notice),
    // each in its own transaction after the retirement decision committed: a job is never cancelled for a retirement that
    // rolled back. A failure is logged and the rest go on (the committed decision's signals and notices still follow): the
    // member stays marked and unretired, and the sweep cancels what is still queued or running on its next pass.
    private async Task CancelJobsAsync(Guid owner, IReadOnlyList<(Guid Conversation, Guid Job)> jobs, CancellationToken token)
    {
        foreach (var (conversation, job) in jobs)
        {
            try { await execJobs.CancelAsync(owner, conversation, job, token); }
            catch (Exception failure) when (failure is not OperationCanceledException || !token.IsCancellationRequested)
            {
                if (logger?.IsEnabled(LogLevel.Error) == true)
                    logger.LogError(failure, "Background job {JobId} of retiring or cancelled subagent conversation {ConversationId} could not be cancelled; " +
                        "the subagent sweep retries when it retires", job, conversation);
            }
        }
    }

    /// <summary>
    /// After members retired (committed): closes their conversations' browser sessions through the owner runtime's
    /// Playwright ownership catalogue, as conversation deletion does (ConversationDeletionSettlement), instead of leaving
    /// them to the runtime's idle limit. A retired member never runs again, so nothing opens a new one meanwhile. Never
    /// starts the owner's Pod (with none running, no browser exists). Best effort by contract: a refused or unconfirmed
    /// close is logged and the sessions still end at the idle limit; the retirement stands either way.
    /// </summary>
    private async Task CloseRetiredBrowsersAsync(Guid owner, IReadOnlyCollection<Guid> conversations, CancellationToken token)
    {
        if (conversations.Count == 0 || owners?.TryRunning(owner) is not { } runtime) return;
        try
        {
            var catalogue = await runtime.GetPlaywrightOwnershipAsync(token);
            foreach (var group in catalogue.Owners.Where(slot => conversations.Contains(slot.ConversationId))
                         .GroupBy(slot => (slot.AgentId, slot.ConversationId)))
            {
                var result = await runtime.ClosePlaywrightSessionsAsync(group.Key.AgentId, group.Key.ConversationId,
                    new(catalogue.Fence, Array.AsReadOnly(group.ToArray())), token);
                if (!(result.ControlAdmitted && result.SettlementConfirmed && result.ResourcesRetired && result.Error is null)
                    && logger?.IsEnabled(LogLevel.Warning) == true)
                    logger.LogWarning("Browser sessions of retired subagent conversation {ConversationId} were not confirmed closed " +
                        "(admitted={Admitted}, settled={Settled}, retired={Retired}); they end at the runtime's idle limit",
                        group.Key.ConversationId, result.ControlAdmitted, result.SettlementConfirmed, result.ResourcesRetired);
            }
        }
        catch (Exception failure) when (failure is IOException or HttpRequestException or TimeoutException or NotSupportedException
                                            or System.Text.Json.JsonException
                                        || failure is OperationCanceledException && !token.IsCancellationRequested)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning(failure, "Browser sessions of retired subagent conversations of owner {OwnerUserId} could not be closed; " +
                    "they end at the runtime's idle limit", owner);
        }
    }

    private sealed record LockedMember(Guid Id, Guid ConversationId, bool Retired, bool Running, Guid? ActiveRun);

    // The parent's own members named by handle, locked in id order (member rows are only ever locked after the team lock and
    // the parent run; NO KEY UPDATE: an activation's insert key-shares its member row).
    private static async Task<List<(string Handle, LockedMember? Member)>> LockMembersAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, RunWorker.RunClaim parent, IReadOnlyList<string> handles, CancellationToken token)
    {
        var found = new Dictionary<string, LockedMember>();
        await using (var command = new NpgsqlCommand($"""
            SELECT m.handle,m.id,m.conversation_id,m.retired_at IS NOT NULL,
                {OccupiesSlotSql("m")} OR EXISTS(SELECT 1 FROM subagent_tasks unreported WHERE unreported.member_id=m.id AND unreported.reported_at IS NULL),
                (SELECT t.id FROM subagent_tasks t JOIN runs r ON r.id=t.id WHERE t.member_id=m.id AND r.status IN ('queued','running')
                    ORDER BY t.created_at DESC LIMIT 1)
            FROM team_members m WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@conversation AND m.handle=ANY(@handles)
            ORDER BY m.id FOR NO KEY UPDATE OF m;
            """, connection, transaction))
        {
            AddParent(command, parent);
            command.Parameters.AddWithValue("handles", handles.ToArray());
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                found[reader.GetString(0)] = new(reader.GetGuid(1), reader.GetGuid(2), reader.GetBoolean(3), reader.GetBoolean(4),
                    reader.IsDBNull(5) ? null : reader.GetGuid(5));
        }
        return handles.Select(handle => (handle, found.GetValueOrDefault(handle))).ToList();
    }

    // The live descendants of each given member (breadth first, so a reversed list is deepest first), locked in id order.
    private static async Task<Dictionary<Guid, List<LockedMember>>> LockSubtreesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid owner, Guid[] roots, CancellationToken token)
    {
        var subtrees = new Dictionary<Guid, List<LockedMember>>();
        if (roots.Length == 0) return subtrees;
        await using var command = new NpgsqlCommand($"""
            WITH RECURSIVE subtree(root,id,level) AS (
                SELECT m.parent_member_id,m.id,1 FROM team_members m WHERE m.parent_member_id=ANY(@roots) AND m.owner_user_id=@owner
                UNION ALL
                SELECT subtree.root,m.id,subtree.level+1 FROM team_members m JOIN subtree ON m.parent_member_id=subtree.id
                WHERE subtree.level < 8),
            locked AS (
                SELECT m.id,m.conversation_id,m.retired_at IS NOT NULL AS retired,
                    {OccupiesSlotSql("m")} OR EXISTS(SELECT 1 FROM subagent_tasks unreported WHERE unreported.member_id=m.id AND unreported.reported_at IS NULL) AS running,
                    (SELECT t.id FROM subagent_tasks t JOIN runs r ON r.id=t.id WHERE t.member_id=m.id AND r.status IN ('queued','running')
                        ORDER BY t.created_at DESC LIMIT 1) AS active_run
                FROM team_members m WHERE m.id IN (SELECT id FROM subtree) AND m.retired_at IS NULL
                ORDER BY m.id FOR NO KEY UPDATE OF m)
            SELECT subtree.root,locked.id,locked.conversation_id,locked.retired,locked.running,locked.active_run
            FROM locked JOIN subtree ON subtree.id=locked.id ORDER BY subtree.root,subtree.level,locked.id;
            """, connection, transaction);
        command.Parameters.AddWithValue("roots", roots);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var root = reader.GetGuid(0);
            if (!subtrees.TryGetValue(root, out var list)) subtrees[root] = list = [];
            list.Add(new(reader.GetGuid(1), reader.GetGuid(2), reader.GetBoolean(3), reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5)));
        }
        return subtrees;
    }

    // Cancels the member's active run (its activation then ends without a report), its pending messages and its wait.
    private static async Task<(bool Changed, Guid? Run, Guid[] Commands)> StopMemberAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, LockedMember member, CancellationToken token)
    {
        Guid? cancelled = null;
        if (member.ActiveRun is { } run && await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction,
                owner, run, token, suppressAutonomousWakes: true) is not null)
        {
            await using var reason = new NpgsqlCommand(
                "UPDATE subagent_tasks SET cancellation_reason=COALESCE(cancellation_reason,@reason) WHERE id=@run AND owner_user_id=@owner",
                connection, transaction);
            reason.Parameters.AddWithValue("reason", ParentCancelledReason);
            reason.Parameters.AddWithValue("run", run);
            reason.Parameters.AddWithValue("owner", owner);
            await reason.ExecuteNonQueryAsync(token);
            cancelled = run;
        }
        var removed = await DeleteLiveWakesAsync(connection, transaction, owner, member.ConversationId, token);
        // A command that moved to the background was part of its run, unlike a background job it started. It ends too, and the
        // notice of its end wakes nobody: the cancelled run saw to that, or else this does.
        await using var commands = new NpgsqlCommand("""
            WITH moved AS MATERIALIZED (
                SELECT job.id,job.status FROM exec_jobs job WHERE job.conversation_id=@conversation AND job.owner_user_id=@owner AND job.moved
                    AND (job.status IN ('queued','running') OR EXISTS(SELECT 1 FROM conversation_wakes notice
                        WHERE notice.kind='exec_job' AND notice.source_id=job.id AND notice.delivered_at IS NULL))),
            revoked AS (
                UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1
                WHERE conversation_id=@conversation AND owner_user_id=@owner AND @idle AND EXISTS(SELECT 1 FROM moved))
            SELECT ARRAY(SELECT id FROM moved WHERE status IN ('queued','running'));
            """, connection, transaction);
        commands.Parameters.AddWithValue("conversation", member.ConversationId);
        commands.Parameters.AddWithValue("owner", owner);
        commands.Parameters.AddWithValue("idle", cancelled is null);
        var running = (Guid[])(await commands.ExecuteScalarAsync(token))!;
        return (cancelled is not null || removed > 0 || running.Length > 0, cancelled, running);
    }

    // The member's pending messages, its wait and the wait's timeout (wakes locked in the wake lock order). Returns how
    // many were removed.
    private static async Task<int> DeleteLiveWakesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        Guid conversation, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            WITH locked AS MATERIALIZED (
                SELECT id FROM conversation_wakes WHERE conversation_id=@conversation AND owner_user_id=@owner
                    AND kind IN ('agent_message','team_wait') AND delivered_at IS NULL
                ORDER BY wake_at, created_at, id FOR UPDATE),
            wakes AS (DELETE FROM conversation_wakes WHERE id IN (SELECT id FROM locked) RETURNING 1),
            waits AS (DELETE FROM team_waits WHERE conversation_id=@conversation AND owner_user_id=@owner RETURNING 1)
            SELECT (SELECT count(*) FROM wakes)+(SELECT count(*) FROM waits);
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        return (int)(long)(await command.ExecuteScalarAsync(token))!;
    }

    /// <summary>
    /// Retires a member (docs/execution.md#subagents): it is no longer resumable, addressable or listed; every undelivered
    /// wake of its conversation goes (messages held for it, notices from its children, its jobs' notices: nobody can act on
    /// them); its conversation stays as the parent's archived history. While one of its background jobs is unsettled it is
    /// marked (retire_deferred_at for the inactivity sweep, which a new activation clears; retire_requested_at for the
    /// parent's retire, which stands), so the notices of the jobs it cancels wake nobody, and retires on a later pass, once
    /// the jobs it returns, cancelled by the caller after commit (CancelJobsAsync), have settled. A notice about to wake it
    /// (PendingNoticeSql) defers it without the sweep's mark, so that notice still wakes it. One statement decides, marks and deletes on one snapshot: a job completion commits
    /// its notice with its settlement, so a completion either is seen (deferred) or committed after it (and its notice is
    /// not deleted). The caller holds the team lock and the member row.
    /// </summary>
    private static async Task<(bool Retired, Guid[] Jobs)> RetireMemberAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid member, Guid conversation, bool requested, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            WITH target AS MATERIALIZED (
                SELECT m.id,{JobsUnsettledSql("m")} AS jobs,{JobsUnsettledSql("m")} OR {PendingNoticeSql("m")} AS deferred FROM team_members m
                WHERE m.id=@member AND m.owner_user_id=@owner AND m.retired_at IS NULL),
            marked AS (
                UPDATE team_members m SET retired_at=CASE WHEN target.deferred THEN NULL ELSE clock_timestamp() END,
                    retire_requested_at=CASE WHEN @requested THEN COALESCE(m.retire_requested_at,clock_timestamp()) ELSE m.retire_requested_at END,
                    retire_deferred_at=CASE WHEN target.jobs AND NOT @requested THEN COALESCE(m.retire_deferred_at,clock_timestamp())
                        ELSE m.retire_deferred_at END
                FROM target WHERE m.id=target.id
                RETURNING m.retired_at IS NOT NULL AS retired),
            locked AS MATERIALIZED (
                SELECT wake.id FROM conversation_wakes wake
                WHERE wake.conversation_id=@conversation AND wake.owner_user_id=@owner AND wake.delivered_at IS NULL
                  AND EXISTS (SELECT 1 FROM target WHERE NOT target.deferred)
                ORDER BY wake.wake_at, wake.created_at, wake.id FOR UPDATE),
            deleted AS (DELETE FROM conversation_wakes WHERE id IN (SELECT id FROM locked))
            SELECT retired,ARRAY(SELECT job.id FROM exec_jobs job WHERE job.conversation_id=@conversation AND job.owner_user_id=@owner
                    AND job.status IN ('queued','running') AND NOT retired ORDER BY job.created_at,job.id)
            FROM marked;
            """, connection, transaction);
        command.Parameters.AddWithValue("member", member);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("requested", requested);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? (reader.GetBoolean(0), reader.GetFieldValue<Guid[]>(1)) : (false, []);
    }

    // ---- team send and team board ----

    // From: how the recipient sees the sender ("parent", "<handle> (your child)", ...).
    // Quiet: a person stopped it, and this message does not start it again (ConversationStop.HeldWakeSql).
    private sealed record Recipient(string Label, Guid Conversation, Guid AuthorityRun, Guid Scope, Guid? ChannelOrigin, bool Idle,
        string From, bool Quiet = false);

    internal async Task<string> SendAsync(RunWorker.RunClaim sender, Guid toolId, SubagentTools.Arguments arguments,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, sender.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        // Budgets and board numbers are decided one at a time per team.
        var self = await LockSelfAsync(connection, transaction, sender, token);
        if (self.Member is not null && self.AuthorityRun is null) throw new InvalidOperationException("This run is not a team activation.");
        await CheckMessageBudgetAsync(connection, transaction, sender, self, token);
        var to = arguments.Handles!;
        var recipients = new List<Recipient>();
        var skipped = new Dictionary<string, string>();
        // With the team's token budget used up no member runs again this turn: a message to one would start an activation
        // only for the sweep to cancel it and report that to the sender's parent (one more parent activation). Said here
        // instead. A member's message to its parent still goes (the budget does not stop the root).
        bool overBudget;
        await using (var budget = new NpgsqlCommand($"SELECT {OverBudgetSql("@team")}", connection, transaction))
        {
            budget.Parameters.AddWithValue("team", self.Team);
            overBudget = await budget.ExecuteScalarAsync(token) is true;
        }
        if (to is [SubagentTools.ParentAddress])
        {
            if (self.Member is null)
                throw new InvalidOperationException("You have no parent agent; address your children by handle or as children.");
            recipients.Add(await ParentRecipientAsync(connection, transaction, self, SubagentTools.ParentAddress, token));
        }
        else
        {
            var broadcast = to is [SubagentTools.ChildrenAddress];
            var reachesParent = (string?)null;
            // A message that has a subagent work again takes a place under the user's number; one to a subagent at work does not.
            var room = await RoomAsync(connection, transaction, self.Team, token);
            // Addressing scope (plan section 3): the sender's children, its siblings and its parent, by handle. Others are
            // reached through the board or a relaying parent, so one deep agent cannot wake (and bill) the whole tree.
            await using (var command = new NpgsqlCommand($"""
                SELECT m.handle,m.conversation_id,s.id,m.retired_at IS NOT NULL,{StateSql("m")} IN ('queued','running','waiting'),
                    NOT EXISTS(SELECT 1 FROM runs active WHERE active.conversation_id=m.conversation_id AND active.status IN ('queued','running')),
                    CASE WHEN m.parent_conversation_id=@conversation THEN 'child'
                        WHEN m.conversation_id=@parent THEN 'parent'
                        WHEN m.parent_conversation_id=@parent AND m.conversation_id<>@conversation THEN 'sibling' END,
                    s.stopped_at IS NOT NULL
                FROM team_members m {LatestActivationSql("m")}
                JOIN execution_scopes s ON s.conversation_id=m.conversation_id AND s.kind='ordinary'
                WHERE m.owner_user_id=@owner AND m.team_conversation_id=@team
                  AND (CASE WHEN @broadcast THEN m.parent_conversation_id=@conversation AND m.retired_at IS NULL ELSE m.handle=ANY(@handles) END)
                ORDER BY m.created_at,m.id
                -- A retirement holds the member row: a send either precedes it (its wake then goes with the member) or sees it.
                FOR SHARE OF m;
                """, connection, transaction))
            {
                AddParent(command, sender);
                command.Parameters.AddWithValue("team", self.Team);
                command.Parameters.AddWithValue("parent", NpgsqlDbType.Uuid, (object?)self.ParentConversation ?? DBNull.Value);
                command.Parameters.AddWithValue("broadcast", broadcast);
                command.Parameters.AddWithValue("handles", to.ToArray());
                var found = new HashSet<string>();
                await using (var reader = await command.ExecuteReaderAsync(token))
                    while (await reader.ReadAsync(token))
                    {
                        var handle = reader.GetString(0);
                        found.Add(handle);
                        // A broadcast reaches active children only, so it never silently resumes (and bills) finished ones.
                        if (broadcast && !reader.GetBoolean(4)) continue;
                        if (reader.GetBoolean(3)) { skipped[handle] = "retired"; continue; }
                        var relation = reader.IsDBNull(6) ? null : reader.GetString(6);
                        if (overBudget && relation is "child" or "sibling") { skipped[handle] = BudgetNotSent; continue; }
                        var quiet = relation == "sibling" && reader.GetBoolean(7);
                        if (relation is "child" or "sibling" && !quiet && !room.Works(handle) && (arguments.Wake ?? true) && !room.TryTake())
                        {
                            skipped[handle] = room.NotSent;
                            continue;
                        }
                        switch (relation)
                        {
                            case "child":
                                recipients.Add(new(handle, reader.GetGuid(1), sender.Id, reader.GetGuid(2), null, reader.GetBoolean(5),
                                    self.Handle is null ? "parent" : $"{self.Handle} (your parent)"));
                                break;
                            case "sibling":
                                // The run that authorized the sender's activation is in the shared parent's conversation.
                                recipients.Add(new(handle, reader.GetGuid(1), self.AuthorityRun!.Value, reader.GetGuid(2), null,
                                    reader.GetBoolean(5), $"{self.Handle} (your sibling)", quiet));
                                break;
                            case "parent":
                                reachesParent = handle;
                                break;
                            default:
                                skipped[handle] = reader.GetGuid(1) == sender.ConversationId ? "yourself"
                                    : "not your parent, child or sibling: post on team board, or ask your parent to relay";
                                break;
                        }
                    }
                if (!broadcast)
                    foreach (var handle in to.Where(handle => !found.Contains(handle))) skipped[handle] = "unknown";
            }
            if (reachesParent is { } parentHandle)
                recipients.Add(await ParentRecipientAsync(connection, transaction, self, parentHandle, token));
            if (broadcast && recipients.Count == 0)
                throw new InvalidOperationException(skipped.Count > 0
                    ? "The team's token budget for this turn is used up: no subagent runs again before the main conversation's next turn. Nothing was sent."
                    : "No child is active; name finished children by handle to resume them.");
        }
        if (recipients.Count > 0)
            await InsertMessageAsync(connection, transaction, sender, self.Team, "message", null, null, arguments.Message!,
                recipients, arguments.Wake ?? true, token);
        var wakes = arguments.Wake ?? true;
        var result = new Dictionary<string, object?>
        {
            ["sent"] = recipients.Select(recipient => recipient.Label).ToArray(),
            ["part"] = arguments.Part is null ? null : (await TaskLedgerStore.AssignAsync(connection, transaction, sender, toolId, arguments.Part,
                null, [.. recipients.Select(recipient => recipient.Label)], token)).Part,
            ["held"] = recipients.Where(recipient => wakes ? recipient.Quiet : recipient.Idle).Select(recipient => recipient.Label).ToArray() is { Length: > 0 } held
                ? held : null,
            ["not_sent"] = skipped.Count == 0 ? null : skipped,
            // A subagent that missed a handle gets the ones it can reach.
            ["siblings"] = self.Member is not null && skipped.ContainsValue("unknown")
                && (await SiblingsAsync(connection, transaction, sender.ConversationId, token)).Siblings is { Count: > 0 } siblings ? siblings : null,
        }.Where(entry => entry.Value is not null).ToDictionary();
        var receipt = JsonSerializer.Serialize(result);
        await CompleteToolAsync(connection, transaction, sender, toolId, receipt, token);
        await transaction.CommitAsync(token);
        if (recipients.Count > 0) conversationWake.Signal();
        NotifyTeam(sender.OwnerUserId, self.ParentConversation ?? sender.ConversationId, self.Team);
        return receipt;
    }

    // The sender's parent, under the run that authorized the sender's activation (as its report is).
    private static async Task<Recipient> ParentRecipientAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        TeamSelf self, string label, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT NOT EXISTS(SELECT 1 FROM runs active WHERE active.conversation_id=@parent AND active.status IN ('queued','running')),
                EXISTS(SELECT 1 FROM execution_scopes WHERE id=@scope AND stopped_at IS NOT NULL);
            """, connection, transaction);
        command.Parameters.AddWithValue("parent", self.ParentConversation!.Value);
        command.Parameters.AddWithValue("scope", self.AuthorityScope!.Value);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return new(label, self.ParentConversation.Value, self.AuthorityRun!.Value, self.AuthorityScope.Value, self.ParentChannelOrigin,
            reader.GetBoolean(0), $"{self.Handle} (your child)", reader.GetBoolean(1));
    }

    // One message, written once and delivered to each recipient (prefill only for each; plan section 7.4).
    private static async Task<Guid> InsertMessageAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim sender, Guid team, string kind, int? number, Guid? replyTo, string body,
        IReadOnlyList<Recipient> recipients, bool wake, CancellationToken token)
    {
        var message = Guid.NewGuid();
        await using var batch = new NpgsqlBatch(connection, transaction);
        var insert = new NpgsqlBatchCommand("""
            INSERT INTO team_messages(id,owner_user_id,team_conversation_id,sender_conversation_id,kind,number,reply_to,body)
            VALUES(@message,@owner,@team,@sender,@kind,@number,@reply_to,@body)
            """);
        insert.Parameters.AddWithValue("message", message);
        insert.Parameters.AddWithValue("owner", sender.OwnerUserId);
        insert.Parameters.AddWithValue("team", team);
        insert.Parameters.AddWithValue("sender", sender.ConversationId);
        insert.Parameters.AddWithValue("kind", kind);
        insert.Parameters.AddWithValue("number", NpgsqlDbType.Integer, (object?)number ?? DBNull.Value);
        insert.Parameters.AddWithValue("reply_to", NpgsqlDbType.Uuid, (object?)replyTo ?? DBNull.Value);
        insert.Parameters.AddWithValue("body", body);
        batch.BatchCommands.Add(insert);
        foreach (var recipient in recipients)
        {
            var deliver = new NpgsqlBatchCommand("""
                WITH delivery AS (
                    INSERT INTO team_message_deliveries(id,owner_user_id,message_id,recipient_conversation_id,authority_run_id,wake)
                    VALUES(@delivery,@owner,@message,@recipient,@authority,@wake) RETURNING id)
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at,
                    channel_origin_event_id)
                SELECT gen_random_uuid(),@owner,@recipient,@scope,'agent_message',id,@content,clock_timestamp(),@origin FROM delivery
                """);
            deliver.Parameters.AddWithValue("delivery", Guid.NewGuid());
            deliver.Parameters.AddWithValue("owner", sender.OwnerUserId);
            deliver.Parameters.AddWithValue("message", message);
            deliver.Parameters.AddWithValue("recipient", recipient.Conversation);
            deliver.Parameters.AddWithValue("authority", recipient.AuthorityRun);
            deliver.Parameters.AddWithValue("wake", wake);
            deliver.Parameters.AddWithValue("scope", recipient.Scope);
            deliver.Parameters.AddWithValue("content", $"[Harness agent message] From: {recipient.From}\n{body}");
            deliver.Parameters.AddWithValue("origin", NpgsqlDbType.Uuid, (object?)recipient.ChannelOrigin ?? DBNull.Value);
            batch.BatchCommands.Add(deliver);
        }
        await batch.ExecuteNonQueryAsync(token);
        return message;
    }

    // Fail fast (plan section 7.8): the team's messages and posts this turn of its root, and a member's in this run.
    private static async Task CheckMessageBudgetAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim sender, TeamSelf self, CancellationToken token)
    {
        var settings = await SubagentSettings.ReadAsync(connection, transaction, token);
        await using var command = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM team_messages WHERE team_conversation_id=@team AND kind<>'task'
                    AND created_at >= harness_team_turn_start(@team)),
                (SELECT count(*) FROM team_messages WHERE sender_conversation_id=@conversation AND owner_user_id=@owner AND kind<>'task'
                    AND created_at >= (SELECT created_at FROM runs WHERE id=@run));
            """, connection, transaction);
        AddParent(command, sender);
        command.Parameters.AddWithValue("team", self.Team);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        var (turn, run) = (reader.GetInt64(0), reader.GetInt64(1));
        if (turn >= settings.MessagesPerTurn)
            throw new InvalidOperationException($"Team message budget reached: {turn} messages and board posts this turn (limit " +
                $"{settings.MessagesPerTurn}). Nothing was sent; finish with what you have, or report.");
        if (self.Member is not null && run >= settings.MessagesPerActivation)
            throw new InvalidOperationException($"Message budget reached: {run} messages and board posts in this run (limit " +
                $"{settings.MessagesPerActivation}). Nothing was sent; put the rest in your report.");
    }

    internal const int MaximumBoardPosts = 20;
    internal const int MaximumBoardCharacters = 16_000;
    internal const int MaximumDigestPosts = 8;
    internal const int MaximumDigestLineCharacters = 160;
    private const int MaximumSiblingTitleCharacters = 60;

    // A board post's author as agents see it: "main" for the team's root, else its handle (marked when retired: handles are
    // never reused, and a retired author can no longer be addressed).
    private const string AuthorSql = """
        CASE WHEN post.sender_conversation_id=post.team_conversation_id THEN 'main'
            ELSE (SELECT author.handle || CASE WHEN author.retired_at IS NULL THEN '' ELSE ' (retired)' END
                FROM team_members author WHERE author.conversation_id=post.sender_conversation_id) END
        """;

    /// <summary>
    /// team board (plan section 3): with a message, a post to the whole team, numbered per team; a reply (reply_to) is also
    /// pushed to the post's author, inline and without waking it unless wake is set. Without a message, the caller's new
    /// posts (advancing its read position) or, with reply_to, that thread. Other posts reach agents as digest lines in
    /// their next status (TeamStatusAsync), never as wakes.
    /// </summary>
    internal async Task<string> BoardAsync(RunWorker.RunClaim caller, Guid toolId, SubagentTools.Arguments arguments,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, caller.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        var self = await LockSelfAsync(connection, transaction, caller, token);
        if (self.Member is null)
        {
            await using var team = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM team_members WHERE team_conversation_id=@conversation)",
                connection, transaction);
            AddParent(team, caller);
            if (await team.ExecuteScalarAsync(token) is not true)
                throw new InvalidOperationException("You have no team yet: the board is shared with the subagents you create.");
        }
        string content;
        if (arguments.Message is { } body)
        {
            await CheckMessageBudgetAsync(connection, transaction, caller, self, token);
            Guid? replyTo = null;
            Recipient? author = null;
            if (arguments.ReplyTo is { } replied)
            {
                await using var target = new NpgsqlCommand("""
                    SELECT id,sender_conversation_id FROM team_messages WHERE team_conversation_id=@team AND number=@number;
                    """, connection, transaction);
                target.Parameters.AddWithValue("team", self.Team);
                target.Parameters.AddWithValue("number", replied);
                Guid authorConversation;
                await using (var reader = await target.ExecuteReaderAsync(token))
                {
                    if (!await reader.ReadAsync(token))
                        throw new InvalidOperationException($"There is no board post #{replied} in this team; nothing was posted.");
                    (replyTo, authorConversation) = (reader.GetGuid(0), reader.GetGuid(1));
                }
                if (authorConversation != caller.ConversationId)
                    author = await AuthorRecipientAsync(connection, transaction, self.Team, authorConversation,
                        $"{self.Handle ?? "main"} (board reply to #{replied})", token);
            }
            int number;
            await using (var next = new NpgsqlCommand(
                "SELECT COALESCE(max(number),0)+1 FROM team_messages WHERE team_conversation_id=@team AND number IS NOT NULL",
                connection, transaction))
            {
                next.Parameters.AddWithValue("team", self.Team);
                number = (int)(await next.ExecuteScalarAsync(token))!;
            }
            // An author that has finished reads the reply when it works again, unless the user's number leaves a place for it now.
            var wakes = arguments.Wake ?? false;
            if (wakes && author is not null && author.Conversation != self.Team)
            {
                var room = await RoomAsync(connection, transaction, self.Team, token);
                wakes = room.Works(author.Label) || room.TryTake();
            }
            await InsertMessageAsync(connection, transaction, caller, self.Team, "post", number, replyTo, body,
                author is null ? [] : [author], wakes, token);
            content = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["posted"] = number,
                ["pushed_to"] = author?.Label,
            }.Where(entry => entry.Value is not null).ToDictionary());
        }
        else content = await ReadBoardAsync(connection, transaction, caller, self.Team, arguments.ReplyTo, token);
        await CompleteToolAsync(connection, transaction, caller, toolId, content, token);
        await transaction.CommitAsync(token);
        if (arguments.Message is not null)
        {
            conversationWake.Signal();
            NotifyTeam(caller.OwnerUserId, caller.ConversationId, self.Team);
        }
        return content;
    }

    // A live board author, addressed under the run that authorizes its own current work: the latest run of a root, or the
    // parent-side run of a member's latest activation (else of the latest message delivered to it). Null when retired.
    private static async Task<Recipient?> AuthorRecipientAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid team,
        Guid author, string from, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            WITH target AS (
                SELECT m.id,m.handle,m.retired_at FROM team_members m WHERE m.conversation_id=@author AND m.team_conversation_id=@team),
            authority AS (
                SELECT r.id,r.execution_scope_id,r.channel_origin_event_id FROM runs r
                WHERE @author=@team AND r.conversation_id=@team ORDER BY r.created_at DESC,r.id DESC LIMIT 1)
            SELECT 'main',a.id,a.execution_scope_id,a.channel_origin_event_id FROM authority a
            UNION ALL
            SELECT t.handle,COALESCE(
                    (SELECT task.parent_run_id FROM subagent_tasks task WHERE task.member_id=t.id ORDER BY task.created_at DESC,task.id DESC LIMIT 1),
                    (SELECT d.authority_run_id FROM team_message_deliveries d JOIN team_messages message ON message.id=d.message_id
                        WHERE d.recipient_conversation_id=@author ORDER BY message.created_at DESC,message.id DESC LIMIT 1)),
                s.id,NULL::uuid
            FROM target t JOIN execution_scopes s ON s.conversation_id=@author AND s.kind='ordinary'
            WHERE t.retired_at IS NULL;
            """, connection, transaction);
        command.Parameters.AddWithValue("author", author);
        command.Parameters.AddWithValue("team", team);
        string label;
        Guid authority, scope;
        Guid? origin;
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token) || reader.IsDBNull(1)) return null;
            (label, authority, scope, origin) = (reader.GetString(0), reader.GetGuid(1), reader.GetGuid(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3));
        }
        await using var idle = new NpgsqlCommand(
            "SELECT NOT EXISTS(SELECT 1 FROM runs active WHERE active.conversation_id=@author AND active.status IN ('queued','running'))",
            connection, transaction);
        idle.Parameters.AddWithValue("author", author);
        return new(label, author, authority, scope, origin, await idle.ExecuteScalarAsync(token) is true, from);
    }

    private sealed record BoardPost(int Number, string Author, int? ReplyTo, string Body);

    private static async Task<string> ReadBoardAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim caller, Guid team, int? thread, CancellationToken token)
    {
        // A thread: the post and every reply below it. Else the caller's unread posts (not its own, not those pushed to it),
        // oldest first; with none unread, the latest posts.
        var posts = new List<BoardPost>();
        long unread = 0, threadPosts = 0;
        await using (var command = new NpgsqlCommand($"""
            WITH RECURSIVE thread(id,level) AS (
                SELECT id,0 FROM team_messages WHERE @thread::integer IS NOT NULL AND team_conversation_id=@team AND number=@thread
                UNION ALL
                SELECT reply.id,thread.level+1 FROM team_messages reply JOIN thread ON reply.reply_to=thread.id
                WHERE reply.kind='post' AND thread.level < 32),
            read_position AS (SELECT COALESCE((SELECT read_through FROM team_board_reads WHERE conversation_id=@conversation), 0) AS through),
            unread AS (
                SELECT post.id FROM team_messages post, read_position
                WHERE @thread::integer IS NULL AND post.team_conversation_id=@team AND post.kind='post' AND post.number > read_position.through
                  AND post.sender_conversation_id<>@conversation
                  AND NOT EXISTS (SELECT 1 FROM team_message_deliveries pushed
                      WHERE pushed.message_id=post.id AND pushed.recipient_conversation_id=@conversation)),
            selected AS (
                SELECT id FROM thread
                UNION ALL SELECT id FROM unread
                UNION ALL SELECT id FROM (SELECT post.id FROM team_messages post WHERE @thread::integer IS NULL
                    AND NOT EXISTS (SELECT 1 FROM unread) AND post.team_conversation_id=@team AND post.kind='post'
                    ORDER BY post.number DESC LIMIT 10) latest)
            SELECT post.number,{AuthorSql},(SELECT replied.number FROM team_messages replied WHERE replied.id=post.reply_to),post.body,
                (SELECT count(*) FROM unread),(SELECT count(*) FROM thread)
            FROM team_messages post WHERE post.id IN (SELECT id FROM selected)
            ORDER BY post.number LIMIT {MaximumBoardPosts};
            """, connection, transaction))
        {
            AddParent(command, caller);
            command.Parameters.AddWithValue("team", team);
            command.Parameters.AddWithValue("thread", NpgsqlDbType.Integer, (object?)thread ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync(token);
            var characters = 0;
            while (await reader.ReadAsync(token))
            {
                (unread, threadPosts) = (reader.GetInt64(4), reader.GetInt64(5));
                var body = reader.GetString(3);
                if (posts.Count > 0 && characters + body.Length > MaximumBoardCharacters) break;
                characters += body.Length;
                posts.Add(new(reader.GetInt32(0), reader.IsDBNull(1) ? "?" : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2), body));
            }
        }
        if (thread is not null && posts.Count == 0)
            throw new InvalidOperationException($"There is no board post #{thread} in this team.");
        var listedUnread = thread is null && unread > 0 ? posts.Count : 0;
        if (listedUnread > 0) await AdvanceBoardReadAsync(connection, transaction, caller.OwnerUserId, caller.ConversationId,
            posts[^1].Number, token);
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["posts"] = posts.Select(post => new Dictionary<string, object?>
            {
                ["n"] = post.Number,
                ["by"] = post.Author,
                ["reply_to"] = post.ReplyTo,
                ["text"] = post.Body,
            }.Where(entry => entry.Value is not null).ToDictionary()),
            // Who a subagent can send to now: some may have been created after its status was written.
            ["siblings"] = thread is null && caller.IsSubagent
                && (await SiblingsAsync(connection, transaction, caller.ConversationId, token)).Siblings is { Count: > 0 } siblings ? siblings : null,
            ["note"] = thread is null && unread == 0 ? (posts.Count == 0 ? "The board is empty." : "No new posts; these are the latest.") : null,
            ["more_unread"] = unread > listedUnread ? unread - listedUnread : null,
            // A thread longer than one read holds is cut at its end, and says so.
            ["more_in_thread"] = threadPosts > posts.Count ? threadPosts - posts.Count : null,
        }.Where(entry => entry.Value is not null).ToDictionary());
    }

    private static async Task AdvanceBoardReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner,
        Guid conversation, int through, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO team_board_reads(conversation_id,owner_user_id,read_through) VALUES(@conversation,@owner,@through)
            ON CONFLICT (conversation_id) DO UPDATE SET read_through=GREATEST(team_board_reads.read_through,EXCLUDED.read_through);
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("through", through);
        await command.ExecuteNonQueryAsync(token);
    }

    // ---- team wait ----

    internal async Task<string> WaitAsync(RunWorker.RunClaim waiter, Guid toolId, SubagentTools.Arguments arguments,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, waiter.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockParentAsync(connection, transaction, waiter, token);
        var settings = await SubagentSettings.ReadAsync(connection, transaction, token);
        var member = waiter.ParentConversationId is not null;
        // A root messages and waits with subagent (it has no team tool); a member with team.
        var tool = member ? SubagentTools.TeamName : SubagentTools.SubagentName;
        // A wait naming handles waits for those members only (all of them, or the first with for: any); each must be one of
        // the waiter's own live members, whose reports are the ones it receives.
        Guid[]? named = null;
        if (arguments.Handles is { Count: > 0 } handles)
        {
            var found = new Dictionary<string, (Guid Id, bool Retired)>(StringComparer.Ordinal);
            await using (var lookup = new NpgsqlCommand("""
                SELECT m.handle,m.id,m.retired_at IS NOT NULL FROM team_members m
                WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@conversation AND m.handle=ANY(@handles);
                """, connection, transaction))
            {
                AddParent(lookup, waiter);
                lookup.Parameters.AddWithValue("handles", handles.ToArray());
                await using var reader = await lookup.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) found[reader.GetString(0)] = (reader.GetGuid(1), reader.GetBoolean(2));
            }
            foreach (var handle in handles)
            {
                if (!found.TryGetValue(handle, out var item))
                    throw new InvalidOperationException($"{handle} is not one of your subagents; nothing to wait for. {tool} wait names " +
                        "members you created.");
                if (item.Retired)
                    throw new InvalidOperationException($"{handle} has retired; its report was delivered. Nothing was waited for.");
            }
            named = handles.Select(handle => found[handle].Id).ToArray();
        }
        bool steered, outstanding, children, exchanged;
        string[] waitingOnMe;
        // exchanged: in this run the agent sent a message or post (it may await the answer), or was given a message other
        // than its task (one that may announce another to come).
        await using (var check = new NpgsqlCommand($"""
            SELECT EXISTS(SELECT 1 FROM conversation_wakes WHERE steering_run_id=@run),
                EXISTS(SELECT 1 FROM team_members m WHERE m.parent_conversation_id=@conversation AND m.retired_at IS NULL
                    AND (@named::uuid[] IS NULL OR m.id=ANY(@named)) AND {OutstandingSql("m")}),
                EXISTS(SELECT 1 FROM conversation_wakes w WHERE w.conversation_id=@conversation AND w.delivered_at IS NULL
                    AND (w.kind='subagent' AND (@named::uuid[] IS NULL OR EXISTS(SELECT 1 FROM subagent_tasks pending_report
                            WHERE pending_report.id=w.source_id AND pending_report.member_id=ANY(@named)))
                        OR w.kind='agent_message')),
                {WaitingOnSql("@conversation")},
                EXISTS(SELECT 1 FROM team_messages sent JOIN runs sending ON sending.id=@run
                    WHERE sent.sender_conversation_id=@conversation AND sent.created_at>=sending.created_at)
                OR EXISTS(SELECT 1 FROM conversation_wakes received
                    JOIN team_message_deliveries delivery ON delivery.id=received.source_id
                    JOIN team_messages message ON message.id=delivery.message_id
                    WHERE received.conversation_id=@conversation AND received.kind='agent_message'
                      AND received.delivered_run_id=@run AND message.kind<>'task');
            """, connection, transaction))
        {
            AddParent(check, waiter);
            check.Parameters.Add(new NpgsqlParameter("named", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = (object?)named ?? DBNull.Value });
            await using var reader = await check.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            (steered, children, outstanding, waitingOnMe, exchanged) = (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetBoolean(2),
                reader.GetFieldValue<string[]>(3), reader.GetBoolean(4));
            outstanding |= children;
        }
        if (steered)
            throw new InvalidOperationException("Events were steered into this run. Process them and finish normally; " +
                $"reports and messages will still resume you. Do not call {tool} wait again in this run.");
        // A member that has asked nobody would sit out the whole default timeout for nothing: a message to it starts it again
        // after it has ended, so ending with its report loses nothing (measured on gemma4: it then reports, or asks first). A
        // wait given its own timeout is deliberate (a sibling's board post is never pushed, so its timeout is how a member
        // waits for one) and stands.
        if (named is not null && !outstanding)
            throw new InvalidOperationException($"Nothing to wait for: {string.Join(", ", arguments.Handles!)} reported already; " +
                "their reports are in your context (subagent status shows them again).");
        if (!outstanding && (!member || (!exchanged && arguments.TimeoutMinutes is null)))
            throw new InvalidOperationException(waitingOnMe.Length > 0
                ? $"Nothing to wait for: {string.Join(", ", waitingOnMe)} wait for your reply. Answer with {tool} send."
                : member
                    ? "Nothing to wait for: you have sent no message in this run and none is pending. To need an answer first, team " +
                        "send your question, then wait; otherwise finish with your report (a later message starts you again)."
                    : "Nothing to wait for: no child is active and no report or message is pending. Continue or give your final answer.");
        // A member always waits with a timeout (its parent may never answer); a root may wait for reports alone.
        int? minutes = arguments.TimeoutMinutes is { } requested ? Math.Min(requested, settings.WaitTimeoutMinutes)
            : member ? settings.WaitTimeoutMinutes : null;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO team_waits(conversation_id,owner_user_id,run_id,tool_execution_id,mode,timeout_at,on_children,members)
            VALUES(@conversation,@owner,@run,@tool,@mode,clock_timestamp()+make_interval(mins => @minutes),@children,@named)
            ON CONFLICT (conversation_id) DO UPDATE SET run_id=EXCLUDED.run_id,tool_execution_id=EXCLUDED.tool_execution_id,
                mode=EXCLUDED.mode,timeout_at=EXCLUDED.timeout_at,on_children=EXCLUDED.on_children,members=EXCLUDED.members,
                created_at=clock_timestamp();
            INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at,channel_origin_event_id)
            SELECT gen_random_uuid(),@owner,@conversation,r.execution_scope_id,'team_wait',@tool,@content,
                clock_timestamp()+make_interval(mins => @minutes),r.channel_origin_event_id
            FROM runs r WHERE r.id=@run AND @minutes IS NOT NULL;
            -- A member's activation that ends waiting reports nothing: its parent already has its message.
            UPDATE subagent_tasks SET ended_waiting=TRUE WHERE id=@run AND owner_user_id=@owner;
            """, connection, transaction))
        {
            AddParent(insert, waiter);
            insert.Parameters.AddWithValue("tool", toolId);
            insert.Parameters.AddWithValue("mode", arguments.WaitForAll ? "all" : "any");
            insert.Parameters.Add(new NpgsqlParameter("named", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = (object?)named ?? DBNull.Value });
            // Waiting on its own children keeps a member outstanding for its parent (OutstandingSql).
            insert.Parameters.AddWithValue("children", children);
            insert.Parameters.AddWithValue("minutes", NpgsqlDbType.Integer, (object?)minutes ?? DBNull.Value);
            insert.Parameters.AddWithValue("content", member
                ? $"[Harness team wait] Timed out after {minutes} min without a message. Proceed on a stated assumption, or report what blocks you."
                : $"[Harness team wait] Timed out after {minutes} min. Check subagent status or continue.");
            await insert.ExecuteNonQueryAsync(token);
        }
        var content = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["status"] = "waiting",
            ["for"] = arguments.WaitForAll ? "all" : "any",
            ["of"] = arguments.Handles is { Count: > 0 } ? arguments.Handles : null,
            ["timeout_min"] = minutes,
        }.Where(entry => entry.Value is not null || entry.Key == "timeout_min").ToDictionary());
        // ReserveSteeringAsync and boundary delivery see this run's wait and deliver nothing more into it.
        await CompleteToolAsync(connection, transaction, waiter, toolId, content, token);
        await transaction.CommitAsync(token);
        conversationWake.Signal();
        return content;
    }

    // ---- Lists for the web client ----

    // ParentHandle: the member that created it, null when the listing conversation did; Depth: 1 for those (relative to
    // the listing conversation, so the team's root sees absolute depths); WaitingFor: reply, children or command while waiting.
    // Branch, BranchStatus (active, parked, abandoned) and Unmerged (commits/files/insertions/deletions, null when
    // nothing is unmerged) describe an isolated member's worktree branch; null for a shared member.
    internal sealed record ListedSubagent(Guid Id, Guid ConversationId, string Handle, string Title, string Status,
        DateTime CreatedAt, DateTime? StartedAt, DateTime? CompletedAt, DateTime? RetiresAt, long PromptTokens,
        long CompletionTokens, double? OutputTokensPerSecond, string? Error, string? ParentHandle, int Depth, string? WaitingFor,
        string? Branch = null, string? BranchStatus = null, SubagentWorktrees.Unmerged? Unmerged = null);
    // TeamMessagesVersion: opaque, it changes when the Team tab's newest page (ReadTeamMessagesAsync without a cursor) can read
    // differently, so the web client rereads it then and not on every snapshot. It is the newest message's (created_at, id)
    // and the team's retired member count. That suffices: a message is written once and never edited; its deliveries and
    // reply target are removed only with whole conversations, and a member conversation goes only with its team's main
    // conversation (the parent's deletion; children are refused); retirement is never undone, so the count only grows.
    // TeamTokens: with a team token budget set (Settings, Subagents), the team's member tokens in the root's current turn and
    // that budget, as the agents' status and `subagent status` give them; null without a budget.
    // MainStopped: the listing conversation is quiet after a person's Stop (ConversationStop); no report wakes it.
    internal sealed record SubagentList(IReadOnlyList<ListedSubagent> Items, bool Truncated, string TeamMessagesVersion,
        TeamTokenUse? TeamTokens = null, bool MainStopped = false);
    internal sealed record TeamTokenUse(long Used, long Budget);

    private static string ItemColumnsSql(string member) => $"""
        {member}.id,{member}.conversation_id,{member}.handle,{member}.title,{StateSql(member)},{member}.created_at,
            (SELECT min(first_run.started_at) FROM subagent_tasks first_task JOIN runs first_run ON first_run.id=first_task.id
                WHERE first_task.member_id={member}.id),
            latest.completed_at,
            CASE WHEN {member}.retired_at IS NULL AND {StateSql(member)} IN ('finished','failed','cancelled')
                THEN {LastActivitySql(member)} + {SubagentSettings.RetirementIntervalSql} END,
            {UsageSql(member)},latest.metrics,
            CASE WHEN latest.settled_at IS NOT NULL THEN COALESCE(latest.cancellation_reason,latest.error)
                ELSE COALESCE(latest.cleanup_error,latest.cancellation_reason,latest.error) END,
            CASE WHEN {member}.parent_conversation_id=@conversation THEN NULL
                ELSE (SELECT listed_parent.handle FROM team_members listed_parent WHERE listed_parent.id={member}.parent_member_id) END,
            CASE WHEN {member}.parent_conversation_id=@conversation THEN 1 ELSE {member}.depth::integer END,
            CASE WHEN {StateSql(member)}='waiting' THEN {WaitingForSql(member)} END,
            member_branch.branch_name,member_branch.status,member_branch.unmerged::text
        """;

    // A member whose creation receipt a rewind hid is never shown.
    private static string VisibleSql(string member) => $"""
        EXISTS(SELECT 1 FROM tool_executions creation WHERE creation.id={member}.creation_tool_id AND {TranscriptVisibility.ToolSql("creation")})
        """;

    private static ListedSubagent ReadItem(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetGuid(1),
        reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetDateTime(5),
        reader.IsDBNull(6) ? null : reader.GetDateTime(6), reader.IsDBNull(7) ? null : reader.GetDateTime(7),
        reader.IsDBNull(8) ? null : reader.GetDateTime(8), reader.GetInt64(9), reader.GetInt64(10),
        ProviderTelemetryContract.DeserializeMetrics(reader.IsDBNull(11) ? null : reader.GetString(11))?.DerivedOutputTokensPerSecond,
        reader.IsDBNull(12) ? null : TextBounds.Truncate(reader.GetString(12), MaximumListedErrorCharacters),
        reader.IsDBNull(13) ? null : reader.GetString(13), reader.GetInt32(14), reader.IsDBNull(15) ? null : reader.GetString(15),
        reader.IsDBNull(16) ? null : reader.GetString(16), reader.IsDBNull(17) ? null : reader.GetString(17),
        SubagentWorktrees.Unmerged.Parse(reader.IsDBNull(18) ? null : reader.GetString(18)));

    /// <summary>
    /// The conversation's team for its live snapshot (docs/execution.md#subagents), or null when it has no live member: for
    /// a team's root every member of the team, nested ones included (the web client draws the tree from ParentHandle), for
    /// a member its own children; each not retired, newest first, at most <see cref="MaximumListed"/> (active members kept
    /// when more exist; <c>Truncated</c> says so). Retired members leave the list; their transcripts stay reachable from
    /// the parent's transcript links.
    /// </summary>
    internal static async Task<SubagentList?> ReadListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT listed.*,(
                SELECT concat_ws(':',(extract(epoch FROM newest.created_at)*1000000)::bigint,newest.id,retired.members)
                FROM (SELECT COALESCE((SELECT team_conversation_id FROM team_members WHERE conversation_id=@conversation), @conversation) AS id) team
                LEFT JOIN LATERAL (SELECT post.created_at,post.id FROM team_messages post
                    WHERE post.team_conversation_id=team.id AND post.owner_user_id=@owner
                    ORDER BY post.created_at DESC,post.id DESC LIMIT 1) newest ON true
                CROSS JOIN LATERAL (SELECT count(*) AS members FROM team_members retired_member
                    WHERE retired_member.team_conversation_id=team.id AND retired_member.retired_at IS NOT NULL) retired
            ),(SELECT {SubagentSettings.TeamTokenBudgetSql}),
            (SELECT CASE WHEN {SubagentSettings.TeamTokenBudgetSql} > 0 THEN harness_team_turn_tokens(
                COALESCE((SELECT team_conversation_id FROM team_members WHERE conversation_id=@conversation), @conversation)) ELSE 0 END),
            EXISTS (SELECT 1 FROM execution_scopes main_scope WHERE main_scope.conversation_id=@conversation AND main_scope.kind='ordinary'
                AND main_scope.stopped_at IS NOT NULL)
            FROM (
                SELECT {ItemColumnsSql("m")},row_number() OVER (ORDER BY {OccupiesSlotSql("m")} DESC,m.created_at DESC,m.id DESC) AS position
                FROM team_members m {LatestActivationSql("m")} {SubagentWorktrees.BranchJoinSql("m")}
                WHERE m.owner_user_id=@owner AND (m.team_conversation_id=@conversation OR m.parent_conversation_id=@conversation)
                  AND m.retired_at IS NULL AND {VisibleSql("m")}
            ) listed WHERE position <= {MaximumListed + 1}
            ORDER BY created_at DESC,id DESC;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        var items = new List<ListedSubagent>();
        var truncated = false;
        string? version = null;
        TeamTokenUse? teamTokens = null;
        var mainStopped = false;
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                version = reader.GetString(20);
                mainStopped = reader.GetBoolean(23);
                if (reader.GetInt64(21) is > 0 and var budget) teamTokens = new(reader.GetInt64(22), budget);
                if (reader.GetInt64(19) > MaximumListed) truncated = true;
                else items.Add(ReadItem(reader));
            }
        return items.Count == 0 ? null : new(items, truncated, version!, teamTokens, mainStopped);
    }

    /// <summary>
    /// The members one parent transcript row refers to, for its "Open subagent" control (any state, retired included),
    /// newest first and at most <see cref="MaximumListed"/>: the member <paramref name="subagent"/> names (a report names
    /// its handle; older reports a UUID), or those of the succeeded tool row <paramref name="toolExecutionId"/>: a
    /// subagent create its member, any other subagent or team receipt the handles it names, and the four tools of
    /// schema 10 the ids their receipts name. Owner-scoped; null when the parent conversation is not the owner's.
    /// Members whose creation a rewind hid are never returned.
    /// </summary>
    internal async Task<IReadOnlyList<ListedSubagent>?> ReadLinkedAsync(Guid ownerUserId, Guid conversationId,
        string? subagent, Guid? toolExecutionId, CancellationToken token)
    {
        if (subagent is null == toolExecutionId is null)
            throw new ArgumentException("Exactly one of the subagent and the tool execution selects the members.");
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, token, System.Data.IsolationLevel.RepeatableRead);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await using (var owned = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner)",
            connection, transaction))
        {
            owned.Parameters.AddWithValue("conversation", conversationId);
            owned.Parameters.AddWithValue("owner", ownerUserId);
            if (await owned.ExecuteScalarAsync(token) is not true) return null;
        }
        var ids = new List<Guid>();
        var handles = new List<string>();
        if (subagent is { } named)
        {
            if (Guid.TryParse(named, out var id)) ids.Add(id);
            else handles.Add(named);
        }
        if (toolExecutionId is { } toolId)
        {
            await using var tool = new NpgsqlCommand("""
                SELECT provider_tool_name,provider_result_content FROM tool_executions
                WHERE id=@tool AND owner_user_id=@owner AND conversation_id=@conversation AND status='succeeded';
                """, connection, transaction);
            tool.Parameters.AddWithValue("tool", toolId);
            tool.Parameters.AddWithValue("owner", ownerUserId);
            tool.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await tool.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return [];
            if (!reader.IsDBNull(1)) ReceiptReferences(reader.GetString(1), ids, handles);
        }
        await using var command = new NpgsqlCommand($"""
            SELECT {ItemColumnsSql("m")}
            FROM team_members m {LatestActivationSql("m")} {SubagentWorktrees.BranchJoinSql("m")}
            WHERE m.owner_user_id=@owner AND {VisibleSql("m")}
                -- Handles are unique in the team: a receipt or report may name a sibling or a nested member.
                AND m.team_conversation_id=COALESCE((SELECT self.team_conversation_id FROM team_members self
                    WHERE self.conversation_id=@conversation), @conversation)
                AND (m.id=ANY(@ids) OR m.handle=ANY(@handles) OR m.creation_tool_id=@creation)
            ORDER BY m.created_at DESC,m.id DESC LIMIT {MaximumListed};
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("ids", ids.ToArray());
        command.Parameters.AddWithValue("handles", handles.ToArray());
        command.Parameters.AddWithValue("creation", NpgsqlDbType.Uuid, (object?)toolExecutionId ?? DBNull.Value);
        var items = new List<ListedSubagent>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) items.Add(ReadItem(reader));
        await transaction.CommitAsync(token);
        return items;
    }

    // The members a Harness-written receipt names: handles (create's handle, status's members, cancel/retire's keys, send's
    // sent, a named wait's of) or, in a schema-10 receipt, subagent ids.
    private static void ReceiptReferences(string receipt, List<Guid> ids, List<string> handles)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(receipt); }
        catch (JsonException) { return; }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            void Handle(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text && SubagentTools.IsHandle(text)
                    && handles.Count < MaximumListed) handles.Add(text);
            }
            void Id(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id) && ids.Count < MaximumListed) ids.Add(id);
            }
            foreach (var property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "handle": Handle(property.Value); break;
                    case "subagent_id": Id(property.Value); break;
                    case "sent" or "of" when property.Value.ValueKind == JsonValueKind.Array:
                        foreach (var item in property.Value.EnumerateArray()) Handle(item);
                        break;
                    case "members" or "subagents" when property.Value.ValueKind == JsonValueKind.Array:
                        foreach (var item in property.Value.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object))
                        {
                            if (item.TryGetProperty("handle", out var handle)) Handle(handle);
                            if (item.TryGetProperty("subagent_id", out var id)) Id(id);
                        }
                        break;
                    default:
                        if (SubagentTools.IsHandle(property.Name)) handles.Add(property.Name);
                        break;
                }
            }
        }
    }

    // ---- Team lines in the status frame (plan sections 3 and 5) ----

    /// <summary>Lines for an agent's next runtime status, and the board post they digest through.</summary>
    internal sealed record TeamStatus(string Lines, int? BoardThrough);

    /// <summary>
    /// For an agent in a team (a root with members, or a member), the lines its next runtime status carries: children waiting
    /// for its reply, one digest line per new board post (not its own, not one pushed to it; at most <see
    /// cref="MaximumDigestPosts"/>, then a count), and the team's token use when a budget is set. Appended to a frame that is
    /// recorded with the run's input and replayed unchanged, so provider prefix caches keep hitting and no call is added. A
    /// coding conversation's main agent (<paramref name="lead"/>, <see cref="CodingLead"/>) also gets its turn's rule, its
    /// <see cref="TaskLedger"/> (<paramref name="ledger"/>, with what <paramref name="shown"/> adds) and its subagents by
    /// state, with or without a team, before them the user's main goal in one of the forms of <paramref name="goals"/>; also
    /// in a run its subagents' reports started, whose status is written anew after a compaction, when the team line in its
    /// input is out of date. A subagent gets its own handle and its siblings (<see cref="SiblingsAsync"/>). Null when there
    /// is nothing to say. With no subagents wanted (<paramref name="number"/> 0, <see cref="SubagentNumber"/>) nobody leads,
    /// and those left over still show. All stays within <paramref name="room"/> characters, for a status beyond its bound
    /// fails the turn: the ledger shrinks first, then the goal, then the names in the other lines are counted. Read-only: the
    /// caller advances the read position (<see cref="RecordDigestAsync"/>) once the frame is recorded.
    /// </summary>
    internal static async Task<TeamStatus?> TeamStatusAsync(string connectionString, RunWorker.RunClaim claim, bool lead, bool ledger,
        CancellationToken token, int number = SubagentNumber.Automatic, TaskLedger.Shown? shown = null,
        IReadOnlyList<string>? goals = null, int room = RuntimeStatusFrames.MaximumContentLength)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        var lines = new List<string>();
        IReadOnlyList<RosterMember> members = [];
        TaskLedger? tasks = null;
        if (lead)
        {
            members = await RosterAsync(ownerDb.Connection, ownerDb.Transaction, claim.ConversationId, token);
            tasks = ledger ? (await TaskLedgerStore.ReadAsync(ownerDb.Connection, ownerDb.Transaction, claim.ConversationId, token))?.Ledger : null;
        }
        var siblings = claim.IsSubagent && await SiblingsAsync(ownerDb.Connection, ownerDb.Transaction, claim.ConversationId, token) is { Siblings.Count: > 0 } known
            ? $"You are {known.Self}. Your siblings: {string.Join("; ", known.Siblings)}." : null;
        Guid team;
        string[] waiting = [];
        long used, budget;
        await using (var command = new NpgsqlCommand($"""
            WITH team AS (
                SELECT COALESCE((SELECT team_conversation_id FROM team_members WHERE conversation_id=@conversation),
                    (SELECT @conversation WHERE EXISTS (SELECT 1 FROM team_members WHERE team_conversation_id=@conversation))) AS id)
            SELECT team.id,{WaitingOnSql("@conversation")},
                CASE WHEN {SubagentSettings.TeamTokenBudgetSql} > 0 THEN harness_team_turn_tokens(team.id) ELSE 0 END,
                {SubagentSettings.TeamTokenBudgetSql}
            FROM team WHERE team.id IS NOT NULL;
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            AddParent(command, claim);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return Status(null);
            (team, waiting, used, budget) = (reader.GetGuid(0), reader.GetFieldValue<string[]>(1), reader.GetInt64(2), reader.GetInt64(3));
        }
        var posts = new List<BoardPost>();
        long fresh = 0;
        await using (var command = new NpgsqlCommand($"""
            WITH fresh AS (
                SELECT post.* FROM team_messages post
                WHERE post.team_conversation_id=@team AND post.kind='post' AND post.sender_conversation_id<>@conversation
                  AND post.number > COALESCE((SELECT read_through FROM team_board_reads WHERE conversation_id=@conversation), 0)
                  AND NOT EXISTS (SELECT 1 FROM team_message_deliveries pushed
                      WHERE pushed.message_id=post.id AND pushed.recipient_conversation_id=@conversation))
            SELECT post.number,{AuthorSql},(SELECT replied.number FROM team_messages replied WHERE replied.id=post.reply_to),
                left(post.body,{MaximumDigestLineCharacters * 2}),(SELECT count(*) FROM fresh)
            FROM fresh post ORDER BY post.number LIMIT {MaximumDigestPosts};
            """, ownerDb.Connection, ownerDb.Transaction))
        {
            AddParent(command, claim);
            command.Parameters.AddWithValue("team", team);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                posts.Add(new(reader.GetInt32(0), reader.IsDBNull(1) ? "?" : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.GetString(3)));
                fresh = reader.GetInt64(4);
            }
        }
        foreach (var post in posts)
            lines.Add($"Board #{post.Number} {post.Author}{(post.ReplyTo is { } replied ? $" (re #{replied})" : "")}: " +
                OneLine(post.Body, MaximumDigestLineCharacters));
        if (fresh > posts.Count) lines.Add($"Board: {fresh - posts.Count} more new posts " +
            $"({(claim.IsSubagent ? SubagentTools.TeamName : SubagentTools.SubagentName)} board reads them).");
        if (budget > 0) lines.Add($"Team tokens this turn: {Compact(used)} of the {Compact(budget)} budget.");
        return Status(posts.Count == 0 ? null : posts[^1].Number);

        TeamStatus? Status(int? boardThrough)
        {
            var rule = lead && number != 0 ? CodingLead.TurnRule(number) + (ledger && tasks is null ? " " + CodingLead.StartLedgerRule : "") : null;
            // Those waiting are the caller's children, and every parent has subagent; a member also has team (its board tool).
            string?[] Others(int names) => [lead ? CodingLead.RosterLine(members, names) : null, siblings, waiting.Length == 0 ? null : WaitingLine(waiting, names), .. lines];
            int Left(IEnumerable<string?> others) => room - others.Append(rule).Sum(line => line is null ? 0 : line.Length + 1);
            var least = (goals is { Count: > 0 } ? goals[^1].Length + 1 : 0) + (tasks is null ? 0 : TaskLedger.ShortestDescription + 1);
            var others = Others(MaximumNamesCharacters);
            if (Left(others) < least) others = Others(ShortNamesCharacters);
            var left = Left(others);
            // A goal leaves the ledger what it needs, at most the room for the names of its parts.
            var needed = tasks is null ? 0 : Math.Min(TaskLedger.NamedDescription, tasks.Describe(members, shown: shown).Length) + 1;
            var goal = goals?.FirstOrDefault(form => left - form.Length - 1 >= needed) ?? goals?.LastOrDefault();
            if (goal is not null) left -= goal.Length + 1;
            string?[] all = [goal, rule, tasks?.Describe(members, Math.Min(TaskLedger.MaximumDescribedCharacters, left - 1), shown), .. others];
            return all.All(line => line is null) ? null : new(string.Join('\n', all.Where(line => line is not null)), boardThrough);
        }
    }

    // What the names of a status line may take, and what they may when the status is full. Those without room are counted.
    private const int MaximumNamesCharacters = 1_100, ShortNamesCharacters = 200;

    private static string OneLine(string text, int maximum) =>
        TextBounds.Ellipsize(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), maximum);

    internal static string WaitingLine(IEnumerable<string> handles, int maximum = int.MaxValue) =>
        $"Team: waiting for your reply: {TaskLedger.Names(handles, maximum)} (answer with subagent send).";

    /// <summary>
    /// A live subagent of a conversation, or a retired one whose branch is parked with unmerged work: its state (as the team
    /// list gives it), whether its branch has unmerged work, and whether it waits for its parent's reply.
    /// </summary>
    internal sealed record RosterMember(string Handle, string State, bool Unmerged, bool AwaitsReply = false)
    {
        internal bool Working => State is "queued" or "running" or "waiting";
        internal bool Retired => State == "retired";
    }

    /// <summary>
    /// The conversation's own subagents that are not retired or left unmerged work, oldest first, at most
    /// <see cref="MaximumListed"/>: when more exist, those at work are kept first, then those with unmerged work, then the newest.
    /// </summary>
    internal static async Task<IReadOnlyList<RosterMember>> RosterAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid conversation, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            WITH live AS (
                SELECT m.handle,{StateSql("m")} AS state,
                    COALESCE(member_branch.status IN ('active','parked') AND member_branch.unmerged IS NOT NULL,FALSE) AS unmerged,
                    {WaitingForSql("m")} AS waiting_for,m.created_at,m.id
                FROM team_members m {LatestActivationSql("m")} {SubagentWorktrees.BranchJoinSql("m")}
                WHERE m.parent_conversation_id=@conversation AND (m.retired_at IS NULL OR member_branch.status='parked') AND {VisibleSql("m")}
            ), listed AS (
                SELECT * FROM live
                ORDER BY (state IN ('queued','running','waiting')) DESC,unmerged DESC,created_at DESC,id DESC LIMIT {MaximumListed})
            SELECT handle,state,unmerged,state='waiting' AND waiting_for='reply' FROM listed ORDER BY created_at,id;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        var roster = new List<RosterMember>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) roster.Add(new(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetBoolean(3)));
        return roster;
    }

    /// <summary>
    /// A subagent's own handle and its siblings (its parent's other subagents that are not retired, which team send reaches),
    /// each as "handle: title (working)", the title on one line and cut at <see cref="MaximumSiblingTitleCharacters"/>: a
    /// status holds them all (<see cref="RuntimeStatusFrames.MaximumContentLength"/>). Its prompt cannot name them all: a
    /// handle exists only once its subagent does. Those at work come first; at most <see cref="MaximumListed"/>.
    /// </summary>
    private static async Task<(string Self, IReadOnlyList<string> Siblings)> SiblingsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid conversation, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT self.handle,m.handle,m.title,m.state
            FROM team_members self LEFT JOIN LATERAL (
                SELECT m.handle,m.title,{StateSql("m")} AS state,m.created_at,m.id
                FROM team_members m {LatestActivationSql("m")}
                WHERE m.parent_conversation_id=self.parent_conversation_id AND m.id<>self.id AND m.retired_at IS NULL AND {VisibleSql("m")}
                ORDER BY ({StateSql("m")} IN ('queued','running','waiting')) DESC,m.created_at,m.id LIMIT {MaximumListed}) m ON TRUE
            WHERE self.conversation_id=@conversation
            ORDER BY (m.state IN ('queued','running','waiting')) DESC,m.created_at,m.id;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        var self = "";
        var siblings = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            self = reader.GetString(0);
            if (reader.IsDBNull(1)) continue;
            var state = reader.GetString(3);
            siblings.Add($"{reader.GetString(1)}: {OneLine(reader.GetString(2), MaximumSiblingTitleCharacters)} " +
                $"({(state is "queued" or "running" or "waiting" ? "working" : state)})");
        }
        return (self, siblings);
    }

    /// <summary>
    /// How many of the run's tool calls after <paramref name="sequence"/> were made before the last of its conversation's
    /// subagents stopped working, when none is at work any more (<see cref="RosterAsync"/>).
    /// </summary>
    internal static async Task<int> CallsBesideSubagentsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        RunWorker.RunClaim claim, int sequence, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT count(*)::integer FROM tool_executions call
            WHERE call.run_id=@run AND call.sequence>@sequence AND call.requested_at<=(
                SELECT max(ended.completed_at) FROM subagent_tasks task JOIN runs ended ON ended.id=task.id
                WHERE task.parent_conversation_id=@conversation);
            """, connection, transaction);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("sequence", sequence);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        return (int)(await command.ExecuteScalarAsync(token))!;
    }

    /// <summary>The digest of <paramref name="status"/> was recorded: its posts are read.</summary>
    internal static async Task RecordDigestAsync(string connectionString, RunWorker.RunClaim claim, TeamStatus status,
        CancellationToken token)
    {
        if (status.BoardThrough is not { } through) return;
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        await AdvanceBoardReadAsync(ownerDb.Connection, ownerDb.Transaction, claim.OwnerUserId, claim.ConversationId, through, token);
    }

    // ---- The Team tab (docs/api.md#team-messages): the board and messages, read-only for the user ----

    internal const int MaximumTeamMessagesPage = 100;

    // Sender and recipients are member handles, or "main" for the team's root.
    internal sealed record TeamMessage(Guid Id, string Kind, int? Number, string Sender, bool SenderRetired, string[] Recipients,
        int? ReplyTo, string Body, DateTime CreatedAt);
    internal sealed record TeamMessagePage(IReadOnlyList<TeamMessage> Items, bool HasMore);

    /// <summary>The position of a team message in its team's order (creation time, then id): a page reads before one.</summary>
    internal readonly record struct TeamMessageCursor(DateTime CreatedAt, Guid Id);

    /// <summary>
    /// The team messages of the conversation's team (it may be the root or any member), the newest
    /// <see cref="MaximumTeamMessagesPage"/> before <paramref name="before"/> in (creation time, id) order, oldest first, so
    /// two messages created at the same instant are never skipped or repeated across pages. Null when the conversation is
    /// not the owner's; an empty page when it has no team.
    /// </summary>
    internal async Task<TeamMessagePage?> ReadTeamMessagesAsync(Guid ownerUserId, Guid conversationId, TeamMessageCursor? before,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
        await using (var owned = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM conversations WHERE id=@conversation AND owner_user_id=@owner)",
            ownerDb.Connection, ownerDb.Transaction))
        {
            owned.Parameters.AddWithValue("conversation", conversationId);
            owned.Parameters.AddWithValue("owner", ownerUserId);
            if (await owned.ExecuteScalarAsync(token) is not true) return null;
        }
        await using var command = new NpgsqlCommand($"""
            WITH team AS (SELECT COALESCE((SELECT team_conversation_id FROM team_members WHERE conversation_id=@conversation), @conversation) AS id)
            SELECT post.id,post.kind,post.number,
                CASE WHEN post.sender_conversation_id=post.team_conversation_id THEN 'main' ELSE sender.handle END,
                sender.retired_at IS NOT NULL,
                ARRAY(SELECT CASE WHEN d.recipient_conversation_id=post.team_conversation_id THEN 'main' ELSE recipient.handle END
                    FROM team_message_deliveries d LEFT JOIN team_members recipient ON recipient.conversation_id=d.recipient_conversation_id
                    WHERE d.message_id=post.id ORDER BY recipient.created_at NULLS FIRST,d.id),
                (SELECT replied.number FROM team_messages replied WHERE replied.id=post.reply_to),post.body,post.created_at
            FROM team_messages post JOIN team ON post.team_conversation_id=team.id
            LEFT JOIN team_members sender ON sender.conversation_id=post.sender_conversation_id
            WHERE post.owner_user_id=@owner AND (@before::timestamptz IS NULL OR (post.created_at,post.id) < (@before,@before_id))
            ORDER BY post.created_at DESC,post.id DESC LIMIT {MaximumTeamMessagesPage + 1};
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("before", NpgsqlDbType.TimestampTz, (object?)before?.CreatedAt ?? DBNull.Value);
        command.Parameters.AddWithValue("before_id", NpgsqlDbType.Uuid, (object?)before?.Id ?? DBNull.Value);
        var items = new List<TeamMessage>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetString(3),
                    reader.GetBoolean(4), reader.GetFieldValue<string[]>(5), reader.IsDBNull(6) ? null : reader.GetInt32(6),
                    reader.GetString(7), reader.GetDateTime(8)));
        var hasMore = items.Count > MaximumTeamMessagesPage;
        if (hasMore) items.RemoveAt(items.Count - 1);
        items.Reverse();
        return new(items, hasMore);
    }

    // ---- Settlement, reports and retirement (SubagentWorker) ----

    // stopped: nothing of the task can still be running (it used no execution environment, or that was proved stopped);
    // only its settlement is unrecorded, which startup recovery (RecoverAsync) completes.
    internal async Task RecordCleanupFailureAsync(Guid ownerUserId, Guid runId, CancellationToken token, bool stopped = false)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE subagent_tasks SET cleanup_error=@error
            WHERE id=@id AND owner_user_id=@owner AND settled_at IS NULL
            RETURNING owner_user_id,parent_conversation_id,(SELECT m.team_conversation_id FROM team_members m WHERE m.id=subagent_tasks.member_id),true;
            """, connection);
        command.Parameters.AddWithValue("error", stopped
            ? "Settlement could not be recorded, but nothing of this task is still running. It is settled when Harness next starts."
            : "Foreground cleanup or settlement could not be confirmed. This task remains quarantined until its execution environment is proved stopped; do not assume its processes stopped.");
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await NotifyChangedParentAsync(ownerDb, command, token);
        wake?.Signal();
    }

    internal async Task SettleAsync(Guid ownerUserId, Guid runId, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            UPDATE subagent_tasks SET settled_at=clock_timestamp() WHERE id=@id AND owner_user_id=@owner AND settled_at IS NULL
            RETURNING owner_user_id,parent_conversation_id,(SELECT m.team_conversation_id FROM team_members m WHERE m.id=subagent_tasks.member_id),cleanup_error IS NOT NULL;
            """, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await NotifyChangedParentAsync(ownerDb, command, token);
        // A settled activation frees a slot: a queued member's start may now be admitted.
        conversationWake.Signal();
        wake?.Signal();
    }

    // Unconfirmed cleanup lists a child as failed with its diagnostic until settlement (ReadListAsync). Both changes
    // happen after the child's run worker last notified the parent, so they notify the parent's stream and the team
    // root's themselves when the listed state changed (the command returns owner, parent, team and whether it did), after
    // committing it: a stream that reloads on the notice must see the change.
    private async Task NotifyChangedParentAsync(OwnerTransaction ownerDb, NpgsqlCommand command, CancellationToken token)
    {
        (Guid Owner, Guid Parent, Guid Team)? changed = null;
        await using (var reader = await command.ExecuteReaderAsync(token))
            if (await reader.ReadAsync(token) && reader.GetBoolean(3)) changed = (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2));
        await ownerDb.CommitAsync(token);
        if (changed is { } listed) NotifyTeam(listed.Owner, listed.Parent, listed.Team);
    }

    // Startup recovery spans every account, one owner's transaction at a time.
    internal async Task RecoverAsync(CancellationToken token)
    {
        foreach (var ownerUserId in await AccountDirectory.AllOwnersAsync(connectionString, token))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token);
            await using var command = new NpgsqlCommand("""
                UPDATE subagent_tasks t SET settled_at=clock_timestamp() FROM runs r
                WHERE t.owner_user_id=@owner AND r.id=t.id AND r.status NOT IN ('queued','running') AND t.settled_at IS NULL;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await command.ExecuteNonQueryAsync(token);
        }
    }

    /// <summary>
    /// Settles, cancels, reports and retires, for every account: a disabled owner's expired activation still ends. No new
    /// work starts here. Returns how long the worker may sleep before something becomes due without a signal: the active
    /// interval while an activation is outstanding, else until the earliest retirement or reminder.
    /// </summary>
    internal async Task<TimeSpan?> ReconcileAsync(CancellationToken token)
    {
        TimeSpan? next = null;
        foreach (var ownerUserId in await AccountDirectory.OwnersWithSubagentWorkAsync(connectionString, token))
        {
            var owner = await ReconcileOwnerAsync(ownerUserId, token);
            if (owner is { } delay && (next is null || delay < next)) next = delay;
        }
        return next;
    }

    private async Task<TimeSpan?> ReconcileOwnerAsync(Guid ownerUserId, CancellationToken token)
    {
        // A listed owner whose work finished since the list was read costs this one round trip.
        // Once the work above a member was revoked nothing it waits for wakes it, so its wait ends here. One in use is left to the next pass.
        bool outstanding;
        Guid[] changedLists;
        await using (var check = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
        {
            await using var command = new NpgsqlCommand("""
                WITH stale AS MATERIALIZED (
                    SELECT wait.conversation_id,member.parent_conversation_id,member.team_conversation_id
                    FROM team_waits wait JOIN team_members member ON member.conversation_id=wait.conversation_id
                    WHERE wait.owner_user_id=@owner AND wait.on_children AND NOT harness_activation_live(wait.run_id)
                    FOR UPDATE OF wait SKIP LOCKED),
                ended AS (DELETE FROM team_waits wait USING stale WHERE wait.conversation_id=stale.conversation_id)
                SELECT EXISTS(SELECT 1 FROM subagent_tasks WHERE owner_user_id=@owner AND reported_at IS NULL),
                    ARRAY(SELECT parent_conversation_id FROM stale UNION SELECT team_conversation_id FROM stale);
                """, check.Connection, check.Transaction);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            (outstanding, changedLists) = (reader.GetBoolean(0), reader.GetFieldValue<Guid[]>(1));
        }
        foreach (var list in changedLists) broadcaster.NotifyDurableStateChanged(ownerUserId, list);
        if (outstanding) await ReportOwnerAsync(ownerUserId, token);
        var retireIn = await RetireDueAsync(ownerUserId, token);
        // Expiry reminders of isolated members with unmerged work (SubagentWorktrees); a sent one is a new wake.
        var (reminded, remindIn) = await SubagentWorktrees.RemindDueAsync(connectionString, ownerUserId, token);
        if (reminded) conversationWake.Signal();
        if (remindIn is { } remind && (retireIn is null || remind < retireIn)) retireIn = remind < ActiveInterval ? ActiveInterval : remind;
        return outstanding ? ActiveInterval : retireIn;
    }

    private async Task ReportOwnerAsync(Guid ownerUserId, CancellationToken token)
    {
        // Bound the batch. No provider calls and no transcript materialization.
        var cancelled = new List<Guid>();
        // The cancelled members' own conversations, and the parents and team roots that list them (ReadListAsync).
        var changedConversations = new HashSet<Guid>();
        var targets = new List<(Guid Id, string Reason, Guid Child, Guid Parent, Guid Team)>();
        await using (var read = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
        {
            // An activation stands while every run above it does (harness_activation_live: a failed or cancelled ancestor ends
            // the whole subtree; a person's Stop of one does not, ConversationStop), within its time limit and its team's token budget.
            await using var command = new NpgsqlCommand($"""
                SELECT t.id,CASE WHEN {SubagentSettings.ExpiredSql("r")}
                    THEN 'Subagent activation exceeded its time limit.'
                    WHEN NOT {VisibleSql("m")} THEN @rewound
                    WHEN NOT harness_activation_live(t.id) THEN 'Parent run failed, was cancelled, or its execution authority was revoked.'
                    ELSE @budget END,
                    t.child_conversation_id,t.parent_conversation_id,m.team_conversation_id
                FROM subagent_tasks t JOIN runs r ON r.id=t.id JOIN team_members m ON m.id=t.member_id
                WHERE t.owner_user_id=@owner AND t.reported_at IS NULL AND r.status IN ('queued','running')
                    AND (NOT harness_activation_live(t.id) OR {SubagentSettings.ExpiredSql("r")}
                        OR NOT {VisibleSql("m")} OR {OverBudgetSql("m.team_conversation_id")}) LIMIT 64;
                """, read.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("rewound", RewoundReason);
            command.Parameters.AddWithValue("budget", BudgetReason);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                targets.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4)));
        }
        foreach (var target in targets)
        {
            await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, token);
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            var mutation = await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction,
                ownerUserId, target.Id, token, suppressAutonomousWakes: true);
            if (mutation is null) continue;
            await using (var reason = new NpgsqlCommand("UPDATE subagent_tasks SET cancellation_reason=@reason WHERE id=@id AND owner_user_id=@owner", connection, transaction))
            {
                reason.Parameters.AddWithValue("id", target.Id);
                reason.Parameters.AddWithValue("owner", ownerUserId);
                reason.Parameters.AddWithValue("reason", target.Reason);
                await reason.ExecuteNonQueryAsync(token);
            }
            await transaction.CommitAsync(token);
            cancelled.Add(target.Id);
            changedConversations.UnionWith([target.Child, target.Parent, target.Team]);
        }
        foreach (var id in cancelled) cancellation.Cancel(id);
        foreach (var conversation in changedConversations) broadcaster.NotifyDurableStateChanged(ownerUserId, conversation);
        // Cancellation may predate worker registration, or happen through a user API.
        await using (var read = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
        {
            await using var command = new NpgsqlCommand("""
                SELECT t.id FROM subagent_tasks t JOIN runs r ON r.id=t.id
                WHERE t.owner_user_id=@owner AND t.settled_at IS NULL AND r.status='cancelled' LIMIT 64;
                """, read.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) cancellation.Cancel(reader.GetGuid(0));
        }
        await using var report = await OwnerDb.BeginAsync(connectionString, ownerUserId, token);
        var reportConnection = report.Connection;
        var tx = report.Transaction;
        // An activation cancelled before it started (by the user or the parent) has no run worker to notify its parent.
        var unstartedLists = new HashSet<Guid>();
        await using (var command = new NpgsqlCommand("""
            UPDATE subagent_tasks t SET settled_at=clock_timestamp() FROM runs r, team_members m
            WHERE t.owner_user_id=@owner AND r.id=t.id AND m.id=t.member_id AND r.status NOT IN ('queued','running') AND r.started_at IS NULL AND t.settled_at IS NULL
            RETURNING t.parent_conversation_id,m.team_conversation_id;
            """, reportConnection, tx))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) unstartedLists.UnionWith([reader.GetGuid(0), reader.GetGuid(1)]);
        }
        var completed = new List<(Guid Id, string Handle, string Status, string? Error, string? Summary, Guid[] Jobs, bool Recovered, bool Silent,
            string Worktree, string[] Working)>();
        await using (var command = new NpgsqlCommand($"""
            SELECT t.id,m.handle,CASE WHEN t.cleanup_error IS NOT NULL AND t.settled_at IS NULL THEN 'cleanup_failed'
                    WHEN r.status='succeeded' THEN CASE WHEN t.cancellation_reason IS NULL THEN 'finished' ELSE 'cancelled' END ELSE r.status END,
                CASE WHEN t.settled_at IS NULL THEN COALESCE(t.cleanup_error,t.cancellation_reason,r.error)
                    ELSE COALESCE(t.cancellation_reason,r.error) END,
                (SELECT content FROM messages msg WHERE msg.run_id=t.id AND msg.role='assistant' ORDER BY msg.run_sequence DESC,msg.id DESC LIMIT 1),
                ARRAY(SELECT j.id FROM exec_jobs j WHERE j.conversation_id=t.child_conversation_id
                    AND (j.status IN ('queued','running')
                        OR (j.started_at IS NOT NULL AND j.process_settled_at IS NULL)
                        OR EXISTS(SELECT 1 FROM conversation_wakes w
                        WHERE w.kind='exec_job' AND w.source_id=j.id AND w.conversation_id=t.child_conversation_id
                            AND w.delivered_at IS NULL AND w.steering_run_id IS NOT NULL))
                    ORDER BY j.created_at,j.id LIMIT 16),
                t.cleanup_error IS NOT NULL AND t.settled_at IS NOT NULL,
                -- Silent: it ended waiting (team wait; the parent has its message), or its parent cancelled it or rewound
                -- its creation.
                t.ended_waiting OR (r.status='cancelled' AND COALESCE(t.cancellation_reason IN (@parent_cancelled,@rewound),FALSE)),
                member_branch.branch_name,member_branch.unmerged::text,
                -- A subagent that the user stopped leaves its own at work.
                CASE WHEN t.cancellation_reason=@user_stopped THEN ARRAY(SELECT working.handle FROM team_members working
                    {LatestActivationSql("working")} WHERE working.parent_member_id=m.id AND {WorkingSql("working")}
                    ORDER BY working.created_at,working.id LIMIT {MaximumStatusItems}) ELSE ARRAY[]::text[] END
            FROM subagent_tasks t JOIN runs r ON r.id=t.id JOIN team_members m ON m.id=t.member_id {SubagentWorktrees.BranchJoinSql("m")}
            WHERE t.owner_user_id=@owner AND t.reported_at IS NULL AND (t.settled_at IS NOT NULL OR t.cleanup_error IS NOT NULL) AND r.status NOT IN ('queued','running')
            ORDER BY t.created_at,t.id LIMIT 32 FOR UPDATE OF t SKIP LOCKED;
            """, reportConnection, tx))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("parent_cancelled", ParentCancelledReason);
            command.Parameters.AddWithValue("rewound", RewoundReason);
            command.Parameters.AddWithValue("user_stopped", UserStoppedReason);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) completed.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetFieldValue<Guid[]>(5), reader.GetBoolean(6), reader.GetBoolean(7),
                SubagentWorktrees.ReportLine(reader.GetString(1), reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9)), reader.GetFieldValue<string[]>(10)));
        }
        foreach (var item in completed)
        {
            var summary = ReportSummary(item.Summary);
            if (!item.Silent)
            {
                var jobNotice = item.Jobs.Length == 0 ? "" : "\nDetached jobs to inspect: " + string.Join(", ", item.Jobs)
                    + ". Manage these with exec_status/exec_cancel; exec_history lists delegated jobs.\n";
                var content = $"[Harness subagent result]\nSubagent: {item.Handle}\nStatus: {item.Status}\n"
                    + (item.Recovered ? "Foreground execution recovery completed. Earlier cleanup warnings in the run diagnostic are historical.\n" : "")
                    + (item.Error is null ? "" : $"Error: {item.Error}\n") + StillWorking(item.Working) + item.Worktree + jobNotice + "\n" + summary;
                await ConversationWakeStore.EnqueueSubagentCompletionAsync(reportConnection, tx, item.Id, content, token);
            }
            await using var command = new NpgsqlCommand("UPDATE subagent_tasks SET summary=@summary,reported_at=clock_timestamp() WHERE id=@id AND owner_user_id=@owner", reportConnection, tx);
            command.Parameters.AddWithValue("id", item.Id);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("summary", summary);
            await command.ExecuteNonQueryAsync(token);
        }
        await report.CommitAsync(token);
        foreach (var list in unstartedLists) broadcaster.NotifyDurableStateChanged(ownerUserId, list);
        // A silent end can also complete a team.wait(for: all), so the scheduler looks again either way.
        if (completed.Count > 0) conversationWake.Signal();
    }

    private static string StillWorking(string[] handles) => handles.Length == 0 ? ""
        : $"Its own subagents are still working: {string.Join(", ", handles)}. They report to it, not to you; it reads their reports when you message it.\n";

    // Retires this owner's members that are due (inactive past the setting, retirement requested, or created in a rewound
    // turn) and returns the time until the next one is due (null: none).
    private async Task<TimeSpan?> RetireDueAsync(Guid ownerUserId, CancellationToken token)
    {
        var due = new List<(Guid Id, Guid Team)>();
        TimeSpan? next = null;
        await using (var read = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
        {
            await using (var command = new NpgsqlCommand($"""
                SELECT m.id,m.team_conversation_id FROM team_members m WHERE m.owner_user_id=@owner AND {RetirementDueSql("m")}
                ORDER BY m.id LIMIT 32;
                """, read.Connection, read.Transaction))
            {
                command.Parameters.AddWithValue("owner", ownerUserId);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) due.Add((reader.GetGuid(0), reader.GetGuid(1)));
            }
            // The next retirement due; one that only waits for its background jobs (or is due now and retires below) is
            // looked at again after a while (a job's end does not signal this worker), not on every pass.
            await using (var soonest = new NpgsqlCommand($"""
                SELECT min(CASE WHEN m.retire_requested_at IS NOT NULL OR m.retire_deferred_at IS NOT NULL OR {LastActivitySql("m")} <= clock_timestamp()-{SubagentSettings.RetirementIntervalSql}
                        THEN @deferred
                        ELSE {LastActivitySql("m")}+{SubagentSettings.RetirementIntervalSql}-clock_timestamp() END)
                FROM team_members m WHERE m.owner_user_id=@owner AND {RetirableSql("m")};
                """, read.Connection, read.Transaction))
            {
                soonest.Parameters.AddWithValue("owner", ownerUserId);
                soonest.Parameters.AddWithValue("deferred", DeferredRetirementInterval);
                if (await soonest.ExecuteScalarAsync(token) is TimeSpan remaining)
                    next = remaining < ActiveInterval ? ActiveInterval : remaining;
            }
        }
        var changedLists = new HashSet<Guid>();
        var cancelJobs = new List<(Guid Conversation, Guid Job)>();
        var retiredConversations = new List<Guid>();
        foreach (var (member, team) in due)
        {
            // Under its team lock, rechecked: a message, an activation or a wait that arrived since keeps the member (the
            // team's controls and the scheduler decide under the same lock).
            await using var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, token);
            await LockTeamAsync(ownerDb.Connection, ownerDb.Transaction, team, token);
            Guid conversation, parent;
            await using (var command = new NpgsqlCommand($"""
                SELECT m.conversation_id,m.parent_conversation_id FROM team_members m
                WHERE m.id=@member AND m.owner_user_id=@owner AND {RetirementDueSql("m")} FOR NO KEY UPDATE OF m;
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                command.Parameters.AddWithValue("member", member);
                command.Parameters.AddWithValue("owner", ownerUserId);
                await using var reader = await command.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token)) continue;
                (conversation, parent) = (reader.GetGuid(0), reader.GetGuid(1));
            }
            var retirement = await RetireMemberAsync(ownerDb.Connection, ownerDb.Transaction, ownerUserId, member, conversation,
                requested: false, token);
            if (retirement.Retired)
            {
                // Under the team lock: an isolated member's branch is parked or abandoned (SubagentWorktrees).
                await SubagentWorktrees.SettleRetiredAsync(ownerDb.Connection, ownerDb.Transaction, member, token);
                changedLists.UnionWith([parent, team]);
                retiredConversations.Add(conversation);
            }
            await ownerDb.CommitAsync(token);
            cancelJobs.AddRange(retirement.Jobs.Select(job => (conversation, job)));
        }
        await CancelJobsAsync(ownerUserId, cancelJobs, token);
        foreach (var list in changedLists) broadcaster.NotifyDurableStateChanged(ownerUserId, list);
        await CloseRetiredBrowsersAsync(ownerUserId, retiredConversations, token);
        return next;
    }

    private static string RetirementDueSql(string member) => $"""
        {RetirableSql(member)} AND ({member}.retire_requested_at IS NOT NULL OR {member}.retire_deferred_at IS NOT NULL OR NOT {VisibleSql(member)}
            OR {LastActivitySql(member)} <= clock_timestamp()-{SubagentSettings.RetirementIntervalSql})
        """;

    // The child's last reply, whole and unchanged (docs/execution.md, Reports).
    internal static string ReportSummary(string? value) => string.IsNullOrWhiteSpace(value) ? "No final summary was produced." : value;

    // The calling run, running under a current execution scope; NO KEY UPDATE, as a run claim: an activation (or a message)
    // authorized by this run key-shares it while its inserter may hold the team lock. delegating: it must also be allowed to create members: a
    // team's root, or a member created below the nesting limit (team_members.delegates; CreateAsync rechecks the limit).
    private static async Task LockParentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim parent, CancellationToken token, bool delegating = false)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT id FROM runs WHERE id=@run AND owner_user_id=@owner AND conversation_id=@conversation AND status='running'
                AND autonomous_epoch=(SELECT autonomous_epoch FROM execution_scopes WHERE id=runs.execution_scope_id)
                {(delegating ? "AND NOT EXISTS(SELECT 1 FROM team_members WHERE conversation_id=@conversation AND NOT delegates)" : "")} FOR NO KEY UPDATE;
            """, connection, transaction);
        AddParent(command, parent);
        if (await command.ExecuteScalarAsync(token) is not Guid)
            throw new InvalidOperationException(delegating
                ? "Delegation requires an active parent run; this subagent is at the nesting limit and cannot delegate."
                : "Team controls require an active run.");
    }

    private static void AddParent(NpgsqlCommand command, RunWorker.RunClaim parent)
    {
        command.Parameters.AddWithValue("run", parent.Id);
        command.Parameters.AddWithValue("owner", parent.OwnerUserId);
        command.Parameters.AddWithValue("conversation", parent.ConversationId);
    }

    private static async Task CompleteToolAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim parent, Guid toolId, string content, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE tool_executions SET status='succeeded',completed_at=clock_timestamp(),provider_result_content=@content,error=NULL,exit_code=0
            WHERE id=@tool AND run_id=@run AND owner_user_id=@owner AND status='running'
                AND EXISTS(SELECT 1 FROM runs WHERE id=@run AND status='running');
            """, connection, transaction);
        command.Parameters.AddWithValue("tool", toolId);
        command.Parameters.AddWithValue("run", parent.Id);
        command.Parameters.AddWithValue("owner", parent.OwnerUserId);
        command.Parameters.AddWithValue("content", content);
        if (await command.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("Subagent control lost its active tool execution.");
    }
}
