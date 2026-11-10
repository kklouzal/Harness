using System.Globalization;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Subagent teams (review/subagents/plan.md, release 1; docs/execution.md#subagents). A member (team_members) is one child
/// agent; each of its runs is an activation (subagent_tasks, keyed by the child run's id), which owns that run's
/// delegation authority, report and cleanup settlement as one delegation always did. Members are started, resumed and
/// asked through agent messages (team_message_deliveries + conversation_wakes kind agent_message), which the wake
/// scheduler turns into activations within the parent's active-children limit (ConversationWakeStore.TryQueueDueRunAsync,
/// InsertActivationSql). Runs remain authoritative for execution state.
/// </summary>
internal sealed class SubagentStore(
    IConfiguration configuration,
    RunCancellationCoordinator cancellation,
    ConversationWakeSignal conversationWake,
    AssistantDeltaBroadcaster broadcaster,
    SubagentWakeSignal? wake = null)
{
    internal const int MaximumSummaryCharacters = 8_000;
    // The parent conversation's live list (ReadListAsync) and a status listing.
    internal const int MaximumListed = 32;
    internal const int MaximumStatusItems = 16;
    internal const int MaximumListedErrorCharacters = 500;
    // An activation its parent cancelled ends without a report: the parent already knows, and a report would wake it.
    internal const string ParentCancelledReason = "Cancelled by its parent.";
    // Likewise an activation of a member whose creation a rewind hid: that turn no longer exists for the parent.
    internal const string RewoundReason = "Its creation was rewound.";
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
            summary text CHECK(char_length(summary) BETWEEN 1 AND 8000),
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
        -- ReadListAsync's bounded probes: a parent's unreported (every active) children, and the children of its current turn's runs.
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_unreported_idx ON subagent_tasks(parent_conversation_id) WHERE reported_at IS NULL;
        CREATE INDEX IF NOT EXISTS subagent_tasks_parent_run_idx ON subagent_tasks(parent_run_id);
        -- ReadListAsync tells a parent's continuation runs (wake deliveries) from the runs that start a turn.
        CREATE INDEX IF NOT EXISTS conversation_wakes_turn_run_idx ON conversation_wakes(delivered_run_id) WHERE delivery_kind='turn';
        """;

    private readonly string connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Postgres configuration is required.");

    // ---- Shared SQL: one definition for every reader, keyed by a team_members alias. ----

    // The member holds one of its parent's active-children slots: an activation queued, running or not yet settled.
    internal static string OccupiesSlotSql(string member) => $"""
        EXISTS (SELECT 1 FROM subagent_tasks slot_task JOIN runs slot_run ON slot_run.id=slot_task.id
            WHERE slot_task.member_id={member}.id AND (slot_run.status IN ('queued','running') OR slot_task.settled_at IS NULL))
        """;

    // An undelivered addressed message that will wake (start or resume) the member.
    internal static string PendingWakeMessageSql(string member) => $"""
        EXISTS (SELECT 1 FROM conversation_wakes pending_message
            JOIN team_message_deliveries pending_delivery ON pending_delivery.id=pending_message.source_id
            WHERE pending_message.conversation_id={member}.conversation_id AND pending_message.kind='agent_message'
              AND pending_message.delivered_at IS NULL AND pending_delivery.wake)
        """;

    // Work its parent still expects from the member: an activation not yet reported, or a message about to start one.
    // team.wait(for: all) holds the parent's report wakes while any child is outstanding (ConversationWakeStore).
    internal static string OutstandingSql(string member) => $"""
        (EXISTS (SELECT 1 FROM subagent_tasks outstanding_task WHERE outstanding_task.member_id={member}.id
            AND outstanding_task.reported_at IS NULL) OR {PendingWakeMessageSql(member)})
        """;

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
            WHEN latest.id IS NULL OR latest.status='cancelled' THEN 'cancelled'
            WHEN latest.status='succeeded' THEN 'finished'
            ELSE 'failed' END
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

    // A member that may retire now: alive, nothing outstanding or running, no pending wait or message, and no parent
    // git_sync merging from its worktree (SubagentWorktrees).
    internal static string RetirableSql(string member) => $"""
        {member}.retired_at IS NULL AND NOT {OccupiesSlotSql(member)} AND NOT {OutstandingSql(member)}
            AND NOT EXISTS (SELECT 1 FROM team_waits retire_wait WHERE retire_wait.conversation_id={member}.conversation_id)
            AND NOT {SubagentWorktrees.MergingSql(member)}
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

    // The team lock: limits, handles and activation admission of one team are decided one at a time. Taken last.
    internal static async Task LockTeamAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid team,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('harness-team:' || @team::text, 0))",
            connection, transaction);
        command.Parameters.AddWithValue("team", team);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// For a run about to be queued in <paramref name="conversation"/>: false when it is a member's conversation whose
    /// parent has no free active-children slot (the start waits; a settling activation signals the scheduler). Takes the
    /// team lock, so concurrent admissions cannot exceed the limit. True for any other conversation.
    /// </summary>
    internal static async Task<bool> AdmitActivationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid conversation, CancellationToken token)
    {
        Guid team;
        await using (var member = new NpgsqlCommand(
            "SELECT team_conversation_id FROM team_members WHERE conversation_id=@conversation AND owner_user_id=@owner AND retired_at IS NULL",
            connection, transaction))
        {
            member.Parameters.AddWithValue("conversation", conversation);
            member.Parameters.AddWithValue("owner", owner);
            var found = await member.ExecuteScalarAsync(token);
            if (found is not Guid value)
            {
                await using var retired = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM team_members WHERE conversation_id=@conversation)",
                    connection, transaction);
                retired.Parameters.AddWithValue("conversation", conversation);
                return await retired.ExecuteScalarAsync(token) is not true; // A retired member never runs again.
            }
            team = value;
        }
        await LockTeamAsync(connection, transaction, team, token);
        await using var slots = new NpgsqlCommand($"""
            SELECT count(*) < {SubagentSettings.ActiveChildrenSql} FROM team_members sibling
            JOIN team_members self ON self.conversation_id=@conversation AND self.owner_user_id=@owner
            WHERE sibling.parent_conversation_id=self.parent_conversation_id AND sibling.owner_user_id=@owner
              AND {OccupiesSlotSql("sibling")};
            """, connection, transaction);
        slots.Parameters.AddWithValue("conversation", conversation);
        slots.Parameters.AddWithValue("owner", owner);
        return await slots.ExecuteScalarAsync(token) is true;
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
        await LockParentAsync(connection, transaction, parent, token, delegating: true);
        // Release 1: only a team's root delegates, so the parent's conversation is the team.
        var team = parent.ConversationId;
        await LockTeamAsync(connection, transaction, team, token);
        var settings = await SubagentSettings.ReadAsync(connection, transaction, token);
        long created, members, occupied;
        await using (var counts = new NpgsqlCommand($"""
            SELECT (SELECT count(*) FROM team_members m JOIN tool_executions creation ON creation.id=m.creation_tool_id
                    WHERE m.parent_conversation_id=@conversation AND creation.run_id=@run),
                (SELECT count(*) FROM team_members WHERE team_conversation_id=@team),
                (SELECT count(*) FROM team_members m WHERE m.parent_conversation_id=@conversation AND {OccupiesSlotSql("m")});
            """, connection, transaction))
        {
            AddParent(counts, parent);
            counts.Parameters.AddWithValue("team", team);
            await using var reader = await counts.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            (created, members, occupied) = (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        }
        if (created >= settings.CreationsPerRun)
            throw new InvalidOperationException($"Delegation limit reached: at most {settings.CreationsPerRun} subagents per parent run. " +
                "Continue existing members with team send instead.");
        var handle = await UnusedHandleAsync(connection, transaction, team, arguments.Title!, members + 1, token);
        var member = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        await using (var command = new NpgsqlCommand("""
            INSERT INTO conversations(id,owner_user_id,agent_id,title,provider_id,selected_model,reasoning_effort)
                SELECT @conversation,@owner,c.agent_id,@conversation_title,r.provider_id,r.provider_model,COALESCE(@effort,r.provider_reasoning_effort)
                FROM conversations c JOIN runs r ON r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=c.id
                WHERE c.id=@parent_conversation AND c.owner_user_id=@owner;
            INSERT INTO team_members(id,owner_user_id,team_conversation_id,parent_conversation_id,depth,conversation_id,handle,title,
                reasoning_effort,creation_tool_id,isolation)
                VALUES(@member,@owner,@team,@parent_conversation,1,@conversation,@handle,@title,@effort,@tool,@isolation);
            INSERT INTO team_messages(id,owner_user_id,team_conversation_id,sender_conversation_id,body)
                VALUES(@message,@owner,@team,@parent_conversation,@prompt);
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
        var content = JsonSerializer.Serialize(new { handle, state = occupied < settings.ActiveChildrenPerAgent ? "starting" : "queued", branch });
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        conversationWake.Signal();
        wake?.Signal();
        broadcaster.NotifyDurableStateChanged(parent.OwnerUserId, parent.ConversationId);
        return content;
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

    // ---- subagent status ----

    internal sealed record MemberStatus(Guid Id, string Handle, string Title, string State, long PromptTokens,
        long CompletionTokens, DateTime LastActivity, string? Summary, string? Error, Guid[] PendingReports,
        string? Branch = null, string? Unmerged = null, string? BranchStatus = null);

    internal async Task<string> StatusAsync(RunWorker.RunClaim parent, Guid toolId, IReadOnlyList<string>? handles,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockParentAsync(connection, transaction, parent, token);
        var settings = await SubagentSettings.ReadAsync(connection, transaction, token);
        var items = new List<MemberStatus>();
        await using (var command = new NpgsqlCommand($"""
            SELECT m.id,m.handle,m.title,{StateSql("m")},{UsageSql("m")},{LastActivitySql("m")},
                -- The latest report as delivered (with its job hand-off), else its retained summary.
                (SELECT COALESCE(w.content,t.summary) FROM subagent_tasks t
                    LEFT JOIN conversation_wakes w ON w.kind='subagent' AND w.source_id=t.id
                    WHERE t.member_id=m.id AND t.reported_at IS NOT NULL AND (w.id IS NOT NULL OR t.summary IS NOT NULL)
                    ORDER BY t.created_at DESC,t.id DESC LIMIT 1),
                CASE WHEN latest.settled_at IS NOT NULL THEN COALESCE(latest.cancellation_reason,latest.error)
                    ELSE COALESCE(latest.cleanup_error,latest.cancellation_reason,latest.error) END,
                ARRAY(SELECT w.id FROM conversation_wakes w JOIN subagent_tasks report ON report.id=w.source_id
                    WHERE w.kind='subagent' AND report.member_id=m.id AND w.conversation_id=@conversation
                      AND w.delivered_at IS NULL AND w.steering_run_id IS NULL),
                member_branch.branch_name,member_branch.unmerged::text,member_branch.status
            FROM team_members m {LatestActivationSql("m")} {SubagentWorktrees.BranchJoinSql("m")}
            WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@conversation
              AND (CASE WHEN @handles::text[] IS NULL THEN m.retired_at IS NULL ELSE m.handle=ANY(@handles) END)
            ORDER BY (m.retired_at IS NULL) DESC,{OccupiesSlotSql("m")} DESC,m.created_at DESC,m.id DESC LIMIT {MaximumStatusItems};
            """, connection, transaction))
        {
            AddParent(command, parent);
            command.Parameters.AddWithValue("handles", NpgsqlDbType.Array | NpgsqlDbType.Text, (object?)handles?.ToArray() ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                items.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt64(4),
                    reader.GetInt64(5), reader.GetDateTime(6), reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetFieldValue<Guid[]>(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.IsDBNull(12) ? null : reader.GetString(12)));
        }
        // A listing delivers a report not yet delivered (and that wake then wakes nobody); a named member's latest report is
        // always included. Wake operations lock the run before its wakes; the parent run is locked above, so observation and
        // tool persistence are indivisible.
        var observed = items.SelectMany(item => item.PendingReports).ToArray();
        if (observed.Length > 0)
        {
            await using var command = new NpgsqlCommand("""
                WITH locked AS MATERIALIZED (
                    SELECT id FROM conversation_wakes WHERE id=ANY(@ids) ORDER BY wake_at, created_at, id FOR UPDATE)
                UPDATE conversation_wakes SET delivered_at=clock_timestamp(),delivery_kind='observed',delivered_run_id=@run
                WHERE id=ANY(ARRAY(SELECT id FROM locked)) AND delivered_at IS NULL AND steering_run_id IS NULL;
                """, connection, transaction);
            command.Parameters.AddWithValue("ids", observed);
            command.Parameters.AddWithValue("run", parent.Id);
            if (await command.ExecuteNonQueryAsync(token) != observed.Length)
                throw new InvalidOperationException("Subagent report delivery changed while recording status.");
        }
        var now = DateTime.UtcNow;
        var listed = items.Select(item => new Dictionary<string, object?>
        {
            ["handle"] = item.Handle,
            ["state"] = item.State,
            ["title"] = item.Title,
            ["tokens"] = TokenPair(item.PromptTokens, item.CompletionTokens),
            ["retires_in_min"] = item.State is "finished" or "failed" or "cancelled"
                ? Math.Max(0, (int)Math.Ceiling((item.LastActivity.AddMinutes(settings.RetirementMinutes) - now).TotalMinutes)) : null,
            ["error"] = item.Error is null ? null : TextBounds.Truncate(item.Error, 500),
            ["report"] = item.PendingReports.Length > 0 || handles is not null ? item.Summary : null,
            // An isolated member: its branch, and its work not yet in yours (or parked/deleted once it retired).
            ["branch"] = item.Branch,
            ["unmerged"] = item.Branch is null ? null : item.BranchStatus is "abandoned" ? "branch deleted"
                : SubagentWorktrees.Unmerged.Parse(item.Unmerged)?.Describe() is { } work
                    ? item.BranchStatus == "parked" ? work + " (branch parked)" : work : "none",
        }.Where(entry => entry.Value is not null).ToDictionary());
        var missing = handles?.Where(handle => items.All(item => item.Handle != handle))
            .Select(handle => new Dictionary<string, object?> { ["handle"] = handle, ["state"] = "unknown" }) ?? [];
        // The whole team's provider tokens, retired members included (the parent's own runs are its own context).
        string teamTokens;
        await using (var team = new NpgsqlCommand("""
            SELECT COALESCE(sum(r.prompt_tokens),0)::bigint,COALESCE(sum(r.completion_tokens),0)::bigint
            FROM team_members m JOIN subagent_tasks t ON t.member_id=m.id JOIN runs r ON r.id=t.id
            WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@conversation;
            """, connection, transaction))
        {
            AddParent(team, parent);
            await using var reader = await team.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            teamTokens = TokenPair(reader.GetInt64(0), reader.GetInt64(1));
        }
        var content = JsonSerializer.Serialize(new { members = listed.Concat(missing), team_tokens = teamTokens });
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
        await LockParentAsync(connection, transaction, parent, token);
        var results = new Dictionary<string, string>();
        var cancelledRuns = new List<Guid>();
        foreach (var (handle, member) in await LockMembersAsync(connection, transaction, parent, handles, token))
        {
            if (member is not { } found) { results[handle] = "unknown"; continue; }
            if (found.Retired) { results[handle] = "retired"; continue; }
            var stopped = await StopMemberAsync(connection, transaction, parent.OwnerUserId, found, token);
            if (stopped.Run is { } run) cancelledRuns.Add(run);
            results[handle] = stopped.Changed ? "cancelled" : "not_active";
        }
        var content = JsonSerializer.Serialize(results);
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        foreach (var run in cancelledRuns) cancellation.Cancel(run);
        wake?.Signal();
        broadcaster.NotifyDurableStateChanged(parent.OwnerUserId, parent.ConversationId);
        return content;
    }

    internal async Task<string> RetireAsync(RunWorker.RunClaim parent, Guid toolId, IReadOnlyList<string> handles,
        CancellationToken token, bool discardUnmerged = false)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, parent.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockParentAsync(connection, transaction, parent, token);
        var results = new Dictionary<string, string>();
        foreach (var (handle, member) in await LockMembersAsync(connection, transaction, parent, handles, token))
        {
            if (member is not { } found) { results[handle] = "unknown"; continue; }
            if (found.Retired) { results[handle] = "retired"; continue; }
            if (found.Running)
            {
                results[handle] = "running: cancel it first, or wait for its report";
                continue;
            }
            // An isolated member's unmerged work is never discarded by accident.
            if (await SubagentWorktrees.RetireRefusalAsync(connection, transaction, found.Id, handle, discardUnmerged, token) is { } refusal)
            {
                results[handle] = refusal;
                continue;
            }
            // A waiting member's wait and a queued member's pending messages end with it.
            await StopMemberAsync(connection, transaction, parent.OwnerUserId, found, token);
            var retired = await RetireMemberAsync(connection, transaction, found.Id, requested: true, token);
            if (retired) await SubagentWorktrees.SettleRetiredAsync(connection, transaction, found.Id, token);
            results[handle] = retired ? "retired" : "retiring once its background jobs settle";
        }
        var content = JsonSerializer.Serialize(results);
        await CompleteToolAsync(connection, transaction, parent, toolId, content, token);
        await transaction.CommitAsync(token);
        wake?.Signal();
        broadcaster.NotifyDurableStateChanged(parent.OwnerUserId, parent.ConversationId);
        return content;
    }

    private sealed record LockedMember(Guid Id, Guid ConversationId, bool Retired, bool Running, Guid? ActiveRun);

    // The parent's own members named by handle, locked in id order (member rows are only ever locked after the parent run).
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
            ORDER BY m.id FOR UPDATE OF m;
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

    // Cancels the member's active run (its activation then ends without a report), its pending messages and its wait.
    private static async Task<(bool Changed, Guid? Run)> StopMemberAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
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
        return (cancelled is not null || removed > 0, cancelled);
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
    /// Retires a member (docs/execution.md#subagents): it is no longer resumable, addressable or listed; its pending wakes
    /// go; its conversation stays as the parent's archived history. Deferred (marked requested) while one of its background
    /// jobs is unsettled. Returns whether it retired now. The caller holds the member row or the sweep's lock.
    /// </summary>
    private static async Task<bool> RetireMemberAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid member,
        bool requested, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            WITH target AS (
                SELECT m.id,m.owner_user_id,m.conversation_id,{JobsUnsettledSql("m")} AS deferred FROM team_members m
                WHERE m.id=@member AND m.retired_at IS NULL),
            marked AS (
                UPDATE team_members m SET retired_at=CASE WHEN target.deferred THEN NULL ELSE clock_timestamp() END,
                    retire_requested_at=CASE WHEN @requested THEN COALESCE(m.retire_requested_at,clock_timestamp()) ELSE m.retire_requested_at END
                FROM target WHERE m.id=target.id
                RETURNING m.retired_at IS NOT NULL AS retired)
            SELECT retired FROM marked;
            """, connection, transaction);
        command.Parameters.AddWithValue("member", member);
        command.Parameters.AddWithValue("requested", requested);
        return await command.ExecuteScalarAsync(token) is true;
    }

    // ---- team send ----

    private sealed record Recipient(string Label, Guid Conversation, Guid AuthorityRun, Guid Scope, Guid? ChannelOrigin, bool Idle);

    internal async Task<string> SendAsync(RunWorker.RunClaim sender, Guid toolId, SubagentTools.Arguments arguments,
        CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, sender.OwnerUserId, token);
        var connection = ownerDb.Connection;
        var transaction = ownerDb.Transaction;
        await LockParentAsync(connection, transaction, sender, token);
        var to = arguments.Handles!;
        var recipients = new List<Recipient>();
        var skipped = new Dictionary<string, string>();
        string from;
        Guid team;
        if (sender.ParentConversationId is { } parentConversation)
        {
            // A member messages its parent (siblings: release 2). The parent's run that authorized this activation is the
            // delivery's authority, as for its report.
            if (to is not [SubagentTools.ParentAddress])
                throw new InvalidOperationException("A subagent can message only its parent (to: parent).");
            await using var command = new NpgsqlCommand("""
                SELECT m.handle,m.team_conversation_id,t.parent_run_id,t.parent_execution_scope_id,p.channel_origin_event_id,
                    NOT EXISTS(SELECT 1 FROM runs active WHERE active.conversation_id=m.parent_conversation_id AND active.status IN ('queued','running'))
                FROM subagent_tasks t JOIN team_members m ON m.id=t.member_id JOIN runs p ON p.id=t.parent_run_id
                WHERE t.id=@run AND t.owner_user_id=@owner;
                """, connection, transaction);
            AddParent(command, sender);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new InvalidOperationException("This run is not a team activation.");
            from = reader.GetString(0) + " (your child)";
            team = reader.GetGuid(1);
            recipients.Add(new(SubagentTools.ParentAddress, parentConversation, reader.GetGuid(2), reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetBoolean(5)));
        }
        else
        {
            if (to is [SubagentTools.ParentAddress])
                throw new InvalidOperationException("You have no parent agent; address your children by handle or as children.");
            from = "parent";
            team = sender.ConversationId;
            var broadcast = to is [SubagentTools.ChildrenAddress];
            await using var command = new NpgsqlCommand($"""
                SELECT m.handle,m.conversation_id,s.id,m.retired_at IS NOT NULL,{StateSql("m")} IN ('queued','running','waiting'),
                    NOT EXISTS(SELECT 1 FROM runs active WHERE active.conversation_id=m.conversation_id AND active.status IN ('queued','running'))
                FROM team_members m {LatestActivationSql("m")}
                JOIN execution_scopes s ON s.conversation_id=m.conversation_id AND s.kind='ordinary'
                WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@conversation
                  AND (CASE WHEN @broadcast THEN m.retired_at IS NULL ELSE m.handle=ANY(@handles) END)
                ORDER BY m.created_at,m.id
                -- A retirement holds the member row: a send either precedes it (its wake then goes with the member) or sees it.
                FOR SHARE OF m;
                """, connection, transaction);
            AddParent(command, sender);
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
                    recipients.Add(new(handle, reader.GetGuid(1), sender.Id, reader.GetGuid(2), null, reader.GetBoolean(5)));
                }
            if (!broadcast)
                foreach (var handle in to.Where(handle => !found.Contains(handle))) skipped[handle] = "unknown";
            if (broadcast && recipients.Count == 0)
                throw new InvalidOperationException("No child is active; name finished children by handle to resume them.");
        }
        if (recipients.Count > 0)
        {
            var message = Guid.NewGuid();
            var content = $"[Harness agent message] From: {from}\n{arguments.Message}";
            await using var batch = new NpgsqlBatch(connection, transaction);
            var insert = new NpgsqlBatchCommand("""
                INSERT INTO team_messages(id,owner_user_id,team_conversation_id,sender_conversation_id,body)
                VALUES(@message,@owner,@team,@sender,@body)
                """);
            insert.Parameters.AddWithValue("message", message);
            insert.Parameters.AddWithValue("owner", sender.OwnerUserId);
            insert.Parameters.AddWithValue("team", team);
            insert.Parameters.AddWithValue("sender", sender.ConversationId);
            insert.Parameters.AddWithValue("body", arguments.Message!);
            batch.BatchCommands.Add(insert);
            foreach (var recipient in recipients)
            {
                var delivery = Guid.NewGuid();
                var deliver = new NpgsqlBatchCommand("""
                    WITH delivery AS (
                        INSERT INTO team_message_deliveries(id,owner_user_id,message_id,recipient_conversation_id,authority_run_id,wake)
                        VALUES(@delivery,@owner,@message,@recipient,@authority,@wake) RETURNING id)
                    INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at,
                        channel_origin_event_id)
                    SELECT gen_random_uuid(),@owner,@recipient,@scope,'agent_message',id,@content,clock_timestamp(),@origin FROM delivery
                    """);
                deliver.Parameters.AddWithValue("delivery", delivery);
                deliver.Parameters.AddWithValue("owner", sender.OwnerUserId);
                deliver.Parameters.AddWithValue("message", message);
                deliver.Parameters.AddWithValue("recipient", recipient.Conversation);
                deliver.Parameters.AddWithValue("authority", recipient.AuthorityRun);
                deliver.Parameters.AddWithValue("wake", arguments.Wake);
                deliver.Parameters.AddWithValue("scope", recipient.Scope);
                deliver.Parameters.AddWithValue("content", content);
                deliver.Parameters.AddWithValue("origin", NpgsqlDbType.Uuid, (object?)recipient.ChannelOrigin ?? DBNull.Value);
                batch.BatchCommands.Add(deliver);
            }
            await batch.ExecuteNonQueryAsync(token);
        }
        var result = new Dictionary<string, object?>
        {
            ["sent"] = recipients.Select(recipient => recipient.Label).ToArray(),
            ["held"] = arguments.Wake ? null : recipients.Where(recipient => recipient.Idle).Select(recipient => recipient.Label).ToArray() is { Length: > 0 } held
                ? held : null,
            ["not_sent"] = skipped.Count == 0 ? null : skipped,
        }.Where(entry => entry.Value is not null).ToDictionary();
        var receipt = JsonSerializer.Serialize(result);
        await CompleteToolAsync(connection, transaction, sender, toolId, receipt, token);
        await transaction.CommitAsync(token);
        if (recipients.Count > 0) conversationWake.Signal();
        broadcaster.NotifyDurableStateChanged(sender.OwnerUserId, sender.ParentConversationId ?? sender.ConversationId);
        return receipt;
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
        bool steered, outstanding;
        string[] waitingOnMe;
        await using (var check = new NpgsqlCommand($"""
            SELECT EXISTS(SELECT 1 FROM conversation_wakes WHERE steering_run_id=@run),
                EXISTS(SELECT 1 FROM team_members m WHERE m.parent_conversation_id=@conversation AND m.retired_at IS NULL AND {OutstandingSql("m")})
                    OR EXISTS(SELECT 1 FROM conversation_wakes w WHERE w.conversation_id=@conversation AND w.kind IN ('subagent','agent_message')
                        AND w.delivered_at IS NULL),
                ARRAY(SELECT m.handle FROM team_members m WHERE m.parent_conversation_id=@conversation AND m.retired_at IS NULL
                    AND EXISTS(SELECT 1 FROM team_waits w WHERE w.conversation_id=m.conversation_id));
            """, connection, transaction))
        {
            AddParent(check, waiter);
            await using var reader = await check.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            (steered, outstanding, waitingOnMe) = (reader.GetBoolean(0), reader.GetBoolean(1), reader.GetFieldValue<string[]>(2));
        }
        if (steered)
            throw new InvalidOperationException("Events were steered into this run. Process them and finish normally; " +
                "reports and messages will still resume you. Do not call team wait again in this run.");
        var member = waiter.ParentConversationId is not null;
        if (!member && !outstanding)
            throw new InvalidOperationException(waitingOnMe.Length > 0
                ? $"Nothing to wait for: {string.Join(", ", waitingOnMe)} wait for your reply. Answer with team send."
                : "Nothing to wait for: no child is active and no report or message is pending. Continue or give your final answer.");
        // A member always waits with a timeout (its parent may never answer); a root may wait for reports alone.
        int? minutes = arguments.TimeoutMinutes is { } requested ? Math.Min(requested, settings.WaitTimeoutMinutes)
            : member ? settings.WaitTimeoutMinutes : null;
        await using (var insert = new NpgsqlCommand("""
            INSERT INTO team_waits(conversation_id,owner_user_id,run_id,tool_execution_id,mode,timeout_at)
            VALUES(@conversation,@owner,@run,@tool,@mode,clock_timestamp()+make_interval(mins => @minutes))
            ON CONFLICT (conversation_id) DO UPDATE SET run_id=EXCLUDED.run_id,tool_execution_id=EXCLUDED.tool_execution_id,
                mode=EXCLUDED.mode,timeout_at=EXCLUDED.timeout_at,created_at=clock_timestamp();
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
            insert.Parameters.AddWithValue("minutes", NpgsqlDbType.Integer, (object?)minutes ?? DBNull.Value);
            insert.Parameters.AddWithValue("content", member
                ? $"[Harness team wait] Timed out after {minutes} min without a message. Proceed on a stated assumption, or report what blocks you."
                : $"[Harness team wait] Timed out after {minutes} min. Check subagent status or continue.");
            await insert.ExecuteNonQueryAsync(token);
        }
        var content = JsonSerializer.Serialize(new { status = "waiting", @for = arguments.WaitForAll ? "all" : "any", timeout_min = minutes });
        // ReserveSteeringAsync and boundary delivery see this run's wait and deliver nothing more into it.
        await CompleteToolAsync(connection, transaction, waiter, toolId, content, token);
        await transaction.CommitAsync(token);
        conversationWake.Signal();
        return content;
    }

    // ---- Lists for the web client ----

    // Branch, BranchStatus (active, parked, abandoned) and Unmerged (commits/files/insertions/deletions, null when
    // nothing is unmerged) describe an isolated member's worktree branch; null for a shared member.
    internal sealed record ListedSubagent(Guid Id, Guid ConversationId, string Handle, string Title, string Status,
        DateTime CreatedAt, DateTime? StartedAt, DateTime? CompletedAt, DateTime? RetiresAt, long PromptTokens,
        long CompletionTokens, double? OutputTokensPerSecond, string? Error, string? Branch = null, string? BranchStatus = null,
        SubagentWorktrees.Unmerged? Unmerged = null);
    internal sealed record SubagentList(IReadOnlyList<ListedSubagent> Items, bool Truncated);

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
        reader.IsDBNull(13) ? null : reader.GetString(13), reader.IsDBNull(14) ? null : reader.GetString(14),
        SubagentWorktrees.Unmerged.Parse(reader.IsDBNull(15) ? null : reader.GetString(15)));

    /// <summary>
    /// The parent conversation's team for its live snapshot (docs/execution.md#subagents), or null when it has no live
    /// member: every member not retired, newest first, at most <see cref="MaximumListed"/> (active members kept when more
    /// exist; <c>Truncated</c> says so). Retired members leave the list; their transcripts stay reachable from the
    /// parent's transcript links.
    /// </summary>
    internal static async Task<SubagentList?> ReadListAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT * FROM (
                SELECT {ItemColumnsSql("m")},row_number() OVER (ORDER BY {OccupiesSlotSql("m")} DESC,m.created_at DESC,m.id DESC) AS position
                FROM team_members m {LatestActivationSql("m")} {SubagentWorktrees.BranchJoinSql("m")}
                WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@conversation AND m.retired_at IS NULL AND {VisibleSql("m")}
            ) listed WHERE position <= {MaximumListed + 1}
            ORDER BY created_at DESC,id DESC;
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        var items = new List<ListedSubagent>();
        var truncated = false;
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                if (reader.GetInt64(16) > MaximumListed) truncated = true;
                else items.Add(ReadItem(reader));
        return items.Count == 0 ? null : new(items, truncated);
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
            WHERE m.owner_user_id=@owner AND m.parent_conversation_id=@conversation AND {VisibleSql("m")}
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
    // sent) or, in a schema-10 receipt, subagent ids.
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
                    case "sent" when property.Value.ValueKind == JsonValueKind.Array:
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
            RETURNING owner_user_id,parent_conversation_id,true;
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
            RETURNING owner_user_id,parent_conversation_id,cleanup_error IS NOT NULL;
            """, connection);
        command.Parameters.AddWithValue("id", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await NotifyChangedParentAsync(ownerDb, command, token);
        // A settled activation frees a slot: a queued member's start may now be admitted.
        conversationWake.Signal();
        wake?.Signal();
    }

    // Unconfirmed cleanup lists a child as failed with its diagnostic until settlement (ReadListAsync). Both changes
    // happen after the child's run worker last notified the parent, so they notify the parent's stream themselves
    // when the listed state changed (the command returns owner, parent and whether it did), after committing
    // it: a stream that reloads on the notice must see the change.
    private async Task NotifyChangedParentAsync(OwnerTransaction ownerDb, NpgsqlCommand command, CancellationToken token)
    {
        (Guid Owner, Guid Parent)? changed = null;
        await using (var reader = await command.ExecuteReaderAsync(token))
            if (await reader.ReadAsync(token) && reader.GetBoolean(2)) changed = (reader.GetGuid(0), reader.GetGuid(1));
        await ownerDb.CommitAsync(token);
        if (changed is { } parent) broadcaster.NotifyDurableStateChanged(parent.Owner, parent.Parent);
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
    /// interval while an activation is outstanding or a job notice unrouted, else until the earliest retirement.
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
        // One batch: a listed owner whose work finished since the list was read costs this one round trip.
        int routed;
        bool outstanding;
        bool unrouted;
        await using (var check = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
        {
            await using var batch = new NpgsqlBatch(check.Connection, check.Transaction);
            var route = new NpgsqlBatchCommand(ConversationWakeStore.RouteTerminalChildJobWakesSql);
            route.Parameters.AddWithValue("owner", ownerUserId);
            batch.BatchCommands.Add(route);
            // After the route: notices it skipped (locked, or beyond its batch) still wait.
            var pending = new NpgsqlBatchCommand("SELECT EXISTS(SELECT 1 FROM subagent_tasks WHERE owner_user_id=@owner AND reported_at IS NULL),"
                + ConversationWakeStore.UnroutedTerminalChildJobWakesSql);
            pending.Parameters.AddWithValue("owner", ownerUserId);
            batch.BatchCommands.Add(pending);
            await using var reader = await batch.ExecuteReaderAsync(token);
            while (reader.FieldCount == 0 && await reader.NextResultAsync(token)) { }
            await reader.ReadAsync(token);
            outstanding = reader.GetBoolean(0);
            unrouted = reader.GetBoolean(1);
            await reader.DisposeAsync();
            routed = route.RecordsAffected;
        }
        if (routed > 0) conversationWake.Signal();
        if (outstanding) await ReportOwnerAsync(ownerUserId, token);
        var retireIn = await RetireDueAsync(ownerUserId, token);
        // Expiry reminders of isolated members with unmerged work (SubagentWorktrees); a sent one is a new wake.
        var (reminded, remindIn) = await SubagentWorktrees.RemindDueAsync(connectionString, ownerUserId, token);
        if (reminded) conversationWake.Signal();
        if (remindIn is { } remind && (retireIn is null || remind < retireIn)) retireIn = remind < ActiveInterval ? ActiveInterval : remind;
        return outstanding || unrouted ? ActiveInterval : retireIn;
    }

    private async Task ReportOwnerAsync(Guid ownerUserId, CancellationToken token)
    {
        // Bound the batch. No provider calls and no transcript materialization.
        var cancelled = new List<Guid>();
        // Parents whose listed children changed status here (ReadListAsync).
        var changedParents = new HashSet<Guid>();
        var targets = new List<(Guid Id, string Reason, Guid Parent)>();
        await using (var read = await OwnerDb.ScopeAsync(connectionString, ownerUserId, token))
        {
            await using var command = new NpgsqlCommand($"""
                SELECT t.id,CASE WHEN t.created_at < clock_timestamp()-{SubagentSettings.ActivationIntervalSql}
                    THEN 'Subagent activation exceeded its time limit.'
                    WHEN NOT {VisibleSql("m")} THEN @rewound
                    ELSE 'Parent run failed, was cancelled, or its execution authority was revoked.' END,
                    t.parent_conversation_id
                FROM subagent_tasks t JOIN runs r ON r.id=t.id JOIN team_members m ON m.id=t.member_id
                JOIN runs parent ON parent.id=t.parent_run_id JOIN execution_scopes s ON s.id=t.parent_execution_scope_id
                WHERE t.owner_user_id=@owner AND t.reported_at IS NULL AND r.status IN ('queued','running')
                    AND (parent.status IN ('failed','cancelled') OR parent.autonomous_epoch<>s.autonomous_epoch
                        OR t.created_at < clock_timestamp()-{SubagentSettings.ActivationIntervalSql} OR NOT {VisibleSql("m")}) LIMIT 64;
                """, read.Connection);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("rewound", RewoundReason);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) targets.Add((reader.GetGuid(0), reader.GetString(1), reader.GetGuid(2)));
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
            changedParents.Add(target.Parent);
        }
        foreach (var id in cancelled) cancellation.Cancel(id);
        foreach (var parent in changedParents) broadcaster.NotifyDurableStateChanged(ownerUserId, parent);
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
        var unstartedParents = new HashSet<Guid>();
        await using (var command = new NpgsqlCommand("""
            UPDATE subagent_tasks t SET settled_at=clock_timestamp() FROM runs r
            WHERE t.owner_user_id=@owner AND r.id=t.id AND r.status NOT IN ('queued','running') AND r.started_at IS NULL AND t.settled_at IS NULL
            RETURNING t.parent_conversation_id;
            """, reportConnection, tx))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) unstartedParents.Add(reader.GetGuid(0));
        }
        var completed = new List<(Guid Id, string Handle, string Status, string? Error, string? Summary, Guid[] Jobs, bool Recovered, bool Silent,
            string Worktree)>();
        await using (var command = new NpgsqlCommand($"""
            SELECT t.id,m.handle,CASE WHEN t.cleanup_error IS NOT NULL AND t.settled_at IS NULL THEN 'cleanup_failed'
                    WHEN r.status='succeeded' THEN 'finished' ELSE r.status END,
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
                member_branch.branch_name,member_branch.unmerged::text
            FROM subagent_tasks t JOIN runs r ON r.id=t.id JOIN team_members m ON m.id=t.member_id {SubagentWorktrees.BranchJoinSql("m")}
            WHERE t.owner_user_id=@owner AND t.reported_at IS NULL AND (t.settled_at IS NOT NULL OR t.cleanup_error IS NOT NULL) AND r.status NOT IN ('queued','running')
            ORDER BY t.created_at,t.id LIMIT 32 FOR UPDATE OF t SKIP LOCKED;
            """, reportConnection, tx))
        {
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("parent_cancelled", ParentCancelledReason);
            command.Parameters.AddWithValue("rewound", RewoundReason);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) completed.Add((reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetFieldValue<Guid[]>(5), reader.GetBoolean(6), reader.GetBoolean(7),
                SubagentWorktrees.ReportLine(reader.GetString(1), reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9))));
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
                    + (item.Error is null ? "" : $"Error: {TextBounds.Truncate(item.Error, 1000)}\n") + item.Worktree + jobNotice + "\n" + summary;
                await ConversationWakeStore.EnqueueSubagentCompletionAsync(reportConnection, tx, item.Id, content, token);
            }
            await using var command = new NpgsqlCommand("UPDATE subagent_tasks SET summary=@summary,reported_at=clock_timestamp() WHERE id=@id AND owner_user_id=@owner", reportConnection, tx);
            command.Parameters.AddWithValue("id", item.Id);
            command.Parameters.AddWithValue("owner", ownerUserId);
            command.Parameters.AddWithValue("summary", summary);
            await command.ExecuteNonQueryAsync(token);
        }
        await report.CommitAsync(token);
        foreach (var parent in unstartedParents) broadcaster.NotifyDurableStateChanged(ownerUserId, parent);
        // A silent end can also complete a team.wait(for: all), so the scheduler looks again either way.
        if (completed.Count > 0) conversationWake.Signal();
    }

    // Retires this owner's members that are due (inactive past the setting, retirement requested, or created in a rewound
    // turn) and returns the time until the next one is due (null: none).
    private async Task<TimeSpan?> RetireDueAsync(Guid ownerUserId, CancellationToken token)
    {
        var changedParents = new HashSet<Guid>();
        TimeSpan? next = null;
        await using (var ownerDb = await OwnerDb.BeginAsync(connectionString, ownerUserId, token))
        {
            var due = new List<(Guid Id, Guid Conversation, Guid Parent)>();
            await using (var command = new NpgsqlCommand($"""
                SELECT m.id,m.conversation_id,m.parent_conversation_id FROM team_members m
                WHERE m.owner_user_id=@owner AND {RetirableSql("m")}
                  AND (m.retire_requested_at IS NOT NULL OR NOT {VisibleSql("m")}
                       OR {LastActivitySql("m")} <= clock_timestamp()-{SubagentSettings.RetirementIntervalSql})
                ORDER BY m.id LIMIT 32 FOR UPDATE OF m SKIP LOCKED;
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                command.Parameters.AddWithValue("owner", ownerUserId);
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token)) due.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2)));
            }
            foreach (var member in due)
            {
                await DeleteLiveWakesAsync(ownerDb.Connection, ownerDb.Transaction, ownerUserId, member.Conversation, token);
                if (await RetireMemberAsync(ownerDb.Connection, ownerDb.Transaction, member.Id, requested: false, token))
                {
                    await SubagentWorktrees.SettleRetiredAsync(ownerDb.Connection, ownerDb.Transaction, member.Id, token);
                    changedParents.Add(member.Parent);
                }
            }
            // The next retirement due; one that only waits for its background jobs is looked at again after a while (a job's
            // end does not signal this worker), not on every pass.
            await using (var soonest = new NpgsqlCommand($"""
                SELECT min(CASE WHEN m.retire_requested_at IS NOT NULL OR {LastActivitySql("m")} <= clock_timestamp()-{SubagentSettings.RetirementIntervalSql}
                        THEN @deferred
                        ELSE {LastActivitySql("m")}+{SubagentSettings.RetirementIntervalSql}-clock_timestamp() END)
                FROM team_members m WHERE m.owner_user_id=@owner AND {RetirableSql("m")};
                """, ownerDb.Connection, ownerDb.Transaction))
            {
                soonest.Parameters.AddWithValue("owner", ownerUserId);
                soonest.Parameters.AddWithValue("deferred", DeferredRetirementInterval);
                if (await soonest.ExecuteScalarAsync(token) is TimeSpan remaining)
                    next = remaining < ActiveInterval ? ActiveInterval : remaining;
            }
            await ownerDb.CommitAsync(token);
        }
        foreach (var parent in changedParents) broadcaster.NotifyDurableStateChanged(ownerUserId, parent);
        return next;
    }

    internal static string ReportSummary(string? value)
    {
        // Normalize the forwarded report, not the canonical child transcript.
        // The wake contract requires trim-stable text; preserve leading code indentation.
        if (string.IsNullOrWhiteSpace(value)) return "No final summary was produced.";
        var summary = value.TrimEnd();
        return summary.Length <= MaximumSummaryCharacters ? summary
            : TextBounds.Truncate(summary, MaximumSummaryCharacters - 100)
                + "\n[Report truncated; full output remains in the child conversation.]";
    }

    // The calling run, running under a current execution scope. delegating: it must also be allowed to create members,
    // which in release 1 is a team's root (members cannot delegate).
    private static async Task LockParentAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim parent, CancellationToken token, bool delegating = false)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT id FROM runs WHERE id=@run AND owner_user_id=@owner AND conversation_id=@conversation AND status='running'
                AND autonomous_epoch=(SELECT autonomous_epoch FROM execution_scopes WHERE id=runs.execution_scope_id)
                {(delegating ? "AND NOT EXISTS(SELECT 1 FROM team_members WHERE conversation_id=@conversation)" : "")} FOR UPDATE;
            """, connection, transaction);
        AddParent(command, parent);
        if (await command.ExecuteScalarAsync(token) is not Guid)
            throw new InvalidOperationException(delegating
                ? "Delegation requires an active parent run; subagents cannot delegate."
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
