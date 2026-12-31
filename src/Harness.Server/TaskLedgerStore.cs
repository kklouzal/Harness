using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// Stores the <see cref="TaskLedger"/> of a coding conversation as whole revisions, each made by one tool call of its lead
/// (the ledger tool, or a subagent call that names a part). A rewind hides a call and with it its revision, so the ledger
/// goes back with the conversation; a compaction changes nothing here, and Clear context ends the ledger with the history.
/// </summary>
internal static class TaskLedgerStore
{
    internal const string WakeKind = "ledger";
    internal const string NoticeHeader = "[Harness task ledger]";
    internal const int DefaultMaximumContinuations = 3;
    internal const int HighestMaximumContinuations = 20;

    // Whatever progress is made: more follow-ups than this since the user's last message are no longer what they asked for.
    internal const int MaximumContinuationsPerRequest = 50;

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS task_ledger_revisions (
            tool_execution_id uuid PRIMARY KEY REFERENCES tool_executions (id) ON DELETE CASCADE,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            conversation_id uuid NOT NULL,
            revision bigint NOT NULL CHECK (revision > 0),
            -- Parts done, dropped or blocked: more of them is progress (ContinueAsync).
            closed_parts integer NOT NULL CHECK (closed_parts >= 0),
            ledger jsonb NOT NULL,
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            UNIQUE (conversation_id, revision),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS task_ledger_enabled boolean NOT NULL DEFAULT TRUE;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS task_ledger_maximum_continuations integer NOT NULL DEFAULT 3
            CONSTRAINT runtime_settings_task_ledger_continuations_check CHECK (task_ledger_maximum_continuations BETWEEN 0 AND 20);

        -- A run's switched-off tools, taken at its claim, include the ledger while its setting is off and without the subagent
        -- tool, whose lead keeps it. Wraps the function of MultiUserMemoryLookups under the name every claim calls.
        CREATE OR REPLACE FUNCTION harness_run_tool_exclusions(p_owner uuid, p_conversation uuid)
            RETURNS text[] LANGUAGE sql STABLE AS $body$
            SELECT CASE WHEN NOT 'ledger' = ANY (excluded) AND ('subagent' = ANY (excluded)
                    OR EXISTS (SELECT 1 FROM runtime_settings WHERE NOT task_ledger_enabled))
                THEN excluded || 'ledger'::text ELSE excluded END
            FROM (SELECT harness_run_channel_exclusions(p_owner, p_conversation) AS excluded) current
        $body$;
        """;

    internal sealed record Stored(TaskLedger Ledger, long Revision, int ClosedParts, DateTime CreatedAt);

    /// <summary>The conversation's ledger as its visible transcript since the last Clear context has it, or null.</summary>
    internal static async Task<Stored?> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid conversation,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT entry.ledger::text,entry.revision,entry.closed_parts,entry.created_at
            FROM task_ledger_revisions entry JOIN tool_executions source ON source.id=entry.tool_execution_id
            WHERE entry.conversation_id=@conversation AND {TranscriptVisibility.ToolSql("source")}
              AND NOT EXISTS (SELECT 1 FROM runs run JOIN execution_scopes scope ON scope.id=run.execution_scope_id
                  WHERE run.id=source.run_id AND scope.context_reset_at>=entry.created_at)
            ORDER BY entry.revision DESC LIMIT 1;
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(TaskLedger.Parse(reader.GetString(0)), reader.GetInt64(1), reader.GetInt32(2), reader.GetDateTime(3)) : null;
    }

    // The number of the conversation's next revision; a rewound one keeps its number. The caller holds the team lock.
    private static async Task<long> NextRevisionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid conversation,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "SELECT COALESCE(max(revision),0)+1 FROM task_ledger_revisions WHERE conversation_id=@conversation;", connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    private static async Task InsertAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunWorker.RunClaim claim, Guid toolId,
        long revision, TaskLedger ledger, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO task_ledger_revisions(tool_execution_id,owner_user_id,conversation_id,revision,closed_parts,ledger)
            VALUES(@tool,@owner,@conversation,@revision,@closed,@ledger);
            """, connection, transaction);
        command.Parameters.AddWithValue("tool", toolId);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("revision", revision);
        command.Parameters.AddWithValue("closed", ledger.ClosedParts);
        command.Parameters.AddWithValue("ledger", NpgsqlDbType.Jsonb, ledger.Serialize());
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>The ledger tool's result: the whole ledger when it reads, else a line on what is next. Under the team lock.</summary>
    internal static async Task<string> ApplyAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunWorker.RunClaim claim,
        Guid toolId, TaskLedgerTool.Arguments arguments, CancellationToken token)
    {
        var stored = await ReadAsync(connection, transaction, claim.ConversationId, token);
        var team = await SubagentStore.RosterAsync(connection, transaction, claim.ConversationId, token);
        if (arguments.Reads)
            return ModelInputJson.Serialize(new { ledger = stored?.Ledger.Describe(team, int.MaxValue) ?? "No ledger yet: give goal and parts to start one." });
        var ledger = TaskLedger.Apply(stored?.Ledger, arguments.Goal, arguments.Parts, team);
        await InsertAsync(connection, transaction, claim, toolId, await NextRevisionAsync(connection, transaction, claim.ConversationId, token),
            ledger, token);
        return ModelInputJson.Serialize(new { ledger = ledger.Summary(team) });
    }

    /// <summary>
    /// Records that subagents were given a part, in the transaction that creates or messages them: the part's id, or null when
    /// none was named or meant (<see cref="TaskLedger.Assign"/>), with a note for a new subagent the ledger does not follow.
    /// Under the team lock.
    /// </summary>
    internal static async Task<(string? Part, string? Note)> AssignAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunWorker.RunClaim claim,
        Guid toolId, string? part, string? title, IReadOnlyList<string> handles, CancellationToken token)
    {
        if (handles.Count == 0 || claim.IsSubagent
            || !(await CodingLead.ReadAsync(connection, transaction, claim.OwnerUserId, claim.ConversationId, claim.Id, token)).Ledger) return default;
        if (await ReadAsync(connection, transaction, claim.ConversationId, token) is not { } stored)
            return part is null ? default : throw new InvalidOperationException(
                $"There is no ledger yet, so no part \"{part}\": write it first with ledger (goal and parts). Nothing was changed.");
        var revision = await NextRevisionAsync(connection, transaction, claim.ConversationId, token);
        if (stored.Ledger.Assign(part, title, handles, revision) is not { } assigned)
            return stored.Ledger.Parts.Any(open => open.State == TaskLedger.Open) ? (null, UntrackedNote) : default;
        await InsertAsync(connection, transaction, claim, toolId, revision, assigned.Ledger, token);
        return (assigned.Part, null);
    }

    internal const string UntrackedNote = "No ledger part was named, so the ledger does not follow this subagent; name it with part.";

    // Follow-ups delivered since the user's last message, and since the ledger last had more closed parts than before.
    private static readonly string ContinuationCountSql = $"""
        WITH request AS (
            SELECT COALESCE(max(created_at),'-infinity') AS at FROM runs
            WHERE conversation_id=@conversation AND owner_user_id=@owner AND NOT {RunResponse.WakeSql("runs")} AND transcript_hidden_by IS NULL
        ), progress AS (
            SELECT COALESCE(min(created_at),'-infinity') AS at FROM task_ledger_revisions
            WHERE conversation_id=@conversation AND closed_parts>=@closed AND created_at>=(SELECT at FROM request))
        SELECT (SELECT at FROM request),
            count(*) FILTER (WHERE wake.created_at>(SELECT at FROM request)),
            count(*) FILTER (WHERE wake.created_at>GREATEST((SELECT at FROM request),(SELECT at FROM progress)))
        FROM conversation_wakes wake
        WHERE wake.conversation_id=@conversation AND wake.owner_user_id=@owner AND wake.kind='ledger' AND wake.delivered_at IS NOT NULL
        """;

    private static async Task<(DateTime RequestedAt, long SinceRequest, long SinceProgress)> CountContinuationsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid owner, Guid conversation, int closedParts, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(ContinuationCountSql, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("closed", closedParts);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (reader.GetDateTime(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    /// <summary>
    /// Whether something continues the conversation without a follow-up: a waiting message of the user, a subagent that works or
    /// has yet to report, a background job, a wait or an undelivered event; or an open question, whose answer does: until then
    /// the agent waits for the user, whatever else ended a turn meanwhile. A job without a time limit is a server or a watcher:
    /// its end may never come, so it continues nothing. Requires @conversation and @owner.
    /// </summary>
    internal static readonly string ResumedElsewhereSql = $"""
        (EXISTS (SELECT 1 FROM team_waits WHERE conversation_id=@conversation)
         OR EXISTS (SELECT 1 FROM pending_user_questions WHERE conversation_id=@conversation)
         OR EXISTS (SELECT 1 FROM exec_jobs WHERE conversation_id=@conversation AND status IN ('queued','running') AND timeout_seconds<>-1)
         -- Becomes the next turn when this transaction commits (promote_pending_run_steering).
         OR EXISTS (SELECT 1 FROM run_steering_requests WHERE conversation_id=@conversation AND delivery_status='pending'
             AND disposition IN ('boundary','queued'))
         -- In one statement with the events: a report is an event from the moment its subagent no longer owes it.
         OR EXISTS (SELECT 1 FROM team_members child WHERE child.parent_conversation_id=@conversation AND child.retired_at IS NULL
             AND {SubagentStore.OutstandingSql("child")})
         OR EXISTS (SELECT 1 FROM conversation_wakes wake WHERE wake.conversation_id=@conversation AND wake.owner_user_id=@owner
             AND wake.delivered_at IS NULL AND {ConversationWakeStore.AutonomousWakeSql}))
        """;

    /// <summary>
    /// Sends a lead on that ended its turn with parts it could go on with and nobody at work: records a follow-up in the
    /// transaction that completes the run, delivered like a subagent's report. Not in Plan mode; not when something else
    /// resumes the conversation (a waiting message of the user, an open question, a subagent that works or has yet to report, a
    /// background job, a wait, an undelivered event); not when the lead did not touch the ledger since the user's last message, so a question
    /// beside the task stays a question; and at most the setting's number of times in a row without progress. A Stop revokes
    /// the follow-up and a later run replaces it
    /// (<see cref="ConversationWakeStore.UnsuppressedWakeSql"/>).
    /// </summary>
    /// <returns>Whether a follow-up was recorded. The scheduler is signalled when any run ends.</returns>
    internal static async Task<bool> ContinueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunWorker.RunClaim claim,
        CancellationToken token)
    {
        if (claim.IsSubagent) return false;
        int maximum;
        await using (var command = new NpgsqlCommand($"""
            SELECT settings.task_ledger_maximum_continuations FROM runtime_settings settings
            WHERE settings.task_ledger_enabled AND settings.task_ledger_maximum_continuations>0
              AND EXISTS (SELECT 1 FROM coding_conversations WHERE conversation_id=@conversation AND owner_user_id=@owner AND mode<>'plan')
              AND EXISTS (SELECT 1 FROM task_ledger_revisions WHERE conversation_id=@conversation)
              AND NOT {ResumedElsewhereSql};
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", claim.ConversationId);
            command.Parameters.AddWithValue("owner", claim.OwnerUserId);
            if (await command.ExecuteScalarAsync(token) is not int found) return false;
            maximum = found;
        }
        if (await ReadAsync(connection, transaction, claim.ConversationId, token) is not { } stored
            || !(await CodingLead.ReadAsync(connection, transaction, claim.OwnerUserId, claim.ConversationId, claim.Id, token)).Ledger) return false;
        var team = await SubagentStore.RosterAsync(connection, transaction, claim.ConversationId, token);
        if (team.Any(member => member.Working) || stored.Ledger.Actionable(team) is not { Count: > 0 } parts) return false;
        var (requestedAt, sinceRequest, sinceProgress) = await CountContinuationsAsync(connection, transaction, claim.OwnerUserId,
            claim.ConversationId, stored.ClosedParts, token);
        if (stored.CreatedAt < requestedAt || sinceProgress >= maximum || sinceRequest >= MaximumContinuationsPerRequest) return false;
        return await SendOnAsync(connection, transaction, claim, WakeKind, Notice(parts, sinceProgress + 1, maximum), token);
    }

    /// <summary>
    /// Records the event that follows a completed turn, delivered like a subagent's report. The task goes on, so the user is not
    /// told that it is complete. A goal's follow-up to a spoken turn has no channel: only text turns are answered with work.
    /// </summary>
    internal static async Task<bool> SendOnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunWorker.RunClaim claim,
        string kind, string content, CancellationToken token)
    {
        await using var insert = new NpgsqlCommand("""
            WITH sent AS (
                INSERT INTO conversation_wakes(id,owner_user_id,conversation_id,execution_scope_id,kind,source_id,content,wake_at,channel_origin_event_id)
                SELECT gen_random_uuid(),run.owner_user_id,run.conversation_id,run.execution_scope_id,@kind,run.id,@content,clock_timestamp(),
                    CASE WHEN @kind='goal' AND EXISTS (SELECT 1 FROM channel_inbound_events spoken
                        WHERE spoken.id=run.channel_origin_event_id AND spoken.channel_mode='voice') THEN NULL ELSE run.channel_origin_event_id END
                FROM runs run WHERE run.id=@run AND run.owner_user_id=@owner AND run.conversation_id=@conversation
                ON CONFLICT (kind,source_id) DO NOTHING RETURNING owner_user_id,source_id
            ), withdrawn AS (
                DELETE FROM user_notification_events event USING sent
                WHERE event.run_id=sent.source_id AND event.owner_user_id=sent.owner_user_id AND event.kind='turn_completed')
            SELECT EXISTS (SELECT 1 FROM sent);
            """, connection, transaction);
        insert.Parameters.AddWithValue("run", claim.Id);
        insert.Parameters.AddWithValue("owner", claim.OwnerUserId);
        insert.Parameters.AddWithValue("conversation", claim.ConversationId);
        insert.Parameters.AddWithValue("kind", kind);
        insert.Parameters.AddWithValue("content", content);
        return (bool)(await insert.ExecuteScalarAsync(token))!;
    }

    /// <summary>The parts a coding lead can go on with, for a goal's follow-up; empty without a ledger in use.</summary>
    internal static async Task<IReadOnlyList<string>> OpenPartsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        RunWorker.RunClaim claim, CancellationToken token)
    {
        await using (var command = new NpgsqlCommand("""
            SELECT task_ledger_enabled AND EXISTS (SELECT 1 FROM coding_conversations WHERE conversation_id=@conversation)
                AND EXISTS (SELECT 1 FROM task_ledger_revisions WHERE conversation_id=@conversation) FROM runtime_settings;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", claim.ConversationId);
            if (await command.ExecuteScalarAsync(token) is not true) return [];
        }
        return await ReadAsync(connection, transaction, claim.ConversationId, token) is { } stored
            && (await CodingLead.ReadAsync(connection, transaction, claim.OwnerUserId, claim.ConversationId, claim.Id, token)).Ledger
            ? stored.Ledger.Actionable(await SubagentStore.RosterAsync(connection, transaction, claim.ConversationId, token)) : [];
    }

    internal static string PartList(IReadOnlyList<string> parts) =>
        string.Join(", ", parts.Take(12)) + (parts.Count > 12 ? $" and {parts.Count - 12} more" : "");

    internal static string Notice(IReadOnlyList<string> parts, long number, int maximum) =>
        $"{NoticeHeader}\nYour turn ended, but these parts can go on and nobody is working on them: {PartList(parts)}.\n" +
        "Go on with the task. If a part is finished and checked, mark it done in the ledger; if it needs the user (a decision, access, " +
        $"their go-ahead), mark it blocked and say what in its note; if it is not wanted any more, drop it.\nSent {number} of at most {maximum} times in a row without progress.";

    /// <summary>The ledger in the conversation snapshot (docs/api.md): each part with its state now and its subagents' handles.</summary>
    internal sealed record View(long Revision, string Goal, DateTime UpdatedAt, long Continuations, int MaximumContinuations,
        IReadOnlyList<ViewPart> Parts);

    internal sealed record ViewPart(string Id, string Title, string? DoneWhen, IReadOnlyList<string> After, string? Note, string State,
        IReadOnlyList<string> Agents);

    /// <summary>Null without a ledger, and while the setting is off.</summary>
    internal static async Task<View?> ReadViewAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid conversation,
        CancellationToken token)
    {
        int maximum;
        await using (var command = new NpgsqlCommand("""
            SELECT task_ledger_maximum_continuations FROM runtime_settings
            WHERE task_ledger_enabled AND EXISTS (SELECT 1 FROM task_ledger_revisions WHERE conversation_id=@conversation);
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("conversation", conversation);
            if (await command.ExecuteScalarAsync(token) is not int found) return null;
            maximum = found;
        }
        if (await ReadAsync(connection, transaction, conversation, token) is not { } stored) return null;
        var team = await SubagentStore.RosterAsync(connection, transaction, conversation, token);
        var (_, _, sinceProgress) = await CountContinuationsAsync(connection, transaction, owner, conversation, stored.ClosedParts, token);
        return new(stored.Revision, stored.Ledger.Goal, stored.CreatedAt, sinceProgress, maximum,
            [.. stored.Ledger.Parts.Select(part => new ViewPart(part.Id, part.Title, part.DoneWhen, part.After, part.Note,
                stored.Ledger.StateOf(part, team), [.. part.Agents.Select(agent => agent.Handle)]))]);
    }
}
