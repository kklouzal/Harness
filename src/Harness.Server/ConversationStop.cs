using Npgsql;
using NpgsqlTypes;

/// <summary>
/// A person's Stop: the Stop button, Escape, /stop (docs/execution.md#after-a-stop). It ends the work of one conversation: its
/// run, its own waits and timers, the notices of its background jobs, its goal. Its subagents go on, at every depth, and the
/// stopped agent stays quiet until someone writes to it: what they send meanwhile waits for its next turn.
/// Everything else that revokes a conversation's work (a rewind, cleared context, a revoked account or binding, a time limit or
/// budget, the agent's own cancel, a stop before a deletion) still ends its subagents too: those raise the scope's epoch without
/// setting <c>stopped_at</c>, and a trigger then ends the team's authority with it.
/// </summary>
internal static class ConversationStop
{
    /// <summary>
    /// Whether a Stop holds this wake for the agent's next turn (requires the query's wake alias). Only a message that the
    /// agent's parent sent after the Stop starts a stopped subagent again; a stopped main agent starts with the person's next
    /// message. Decided when the wake would start a run, so a report written in the same moment as the Stop is held too.
    /// </summary>
    internal const string HeldWakeSql = """
        EXISTS (SELECT 1 FROM execution_scopes quiet_scope WHERE quiet_scope.id=wake.execution_scope_id AND quiet_scope.stopped_at IS NOT NULL
            AND NOT (wake.kind='agent_message' AND wake.created_at > quiet_scope.stopped_at AND EXISTS (
                SELECT 1 FROM team_message_deliveries quiet_delivery
                JOIN team_messages quiet_message ON quiet_message.id=quiet_delivery.message_id
                JOIN team_members quiet_member ON quiet_member.conversation_id=wake.conversation_id
                WHERE quiet_delivery.id=wake.source_id AND quiet_message.sender_conversation_id=quiet_member.parent_conversation_id)))
        """;

    /// <summary>
    /// Whether this wake was held by a Stop that the run ended (requires the wake alias and @run_id). That run takes it with its first request,
    /// whichever channel or voice device it answers: the agent has one next turn, and a report must not wait for a second one.
    /// </summary>
    internal const string HeldForRunSql = """
        (wake.kind IN ('subagent','agent_message','team_notice') AND EXISTS (
            SELECT 1 FROM execution_scopes resumed_scope JOIN runs resumed_run ON resumed_run.id=resumed_scope.resumed_run_id
            WHERE resumed_scope.id=wake.execution_scope_id AND resumed_run.id=@run_id AND wake.created_at <= resumed_run.created_at))
        """;

    /// <summary>
    /// Schema 73. team_epoch: the scope's subagents stand while the run that authorized them has at least this epoch; null (never
    /// stopped by a person since the last revocation) reads as autonomous_epoch. stopped_at: quiet since then. resumed_run_id: the first
    /// run after the last Stop. team_goes_on: this run was stopped by a person, or interrupted by a message; what it started goes on.
    /// </summary>
    internal static readonly string SchemaSql = $"""
        ALTER TABLE execution_scopes ADD COLUMN IF NOT EXISTS team_epoch bigint,
            ADD COLUMN IF NOT EXISTS stopped_at timestamptz,
            ADD COLUMN IF NOT EXISTS resumed_run_id uuid;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS team_goes_on boolean NOT NULL DEFAULT FALSE;
        -- Few scopes are quiet: without this the query for due wakes reads every scope for each wake.
        CREATE INDEX IF NOT EXISTS execution_scopes_stopped_idx ON execution_scopes (id) WHERE stopped_at IS NOT NULL;

        CREATE OR REPLACE FUNCTION harness_end_team_with_scope() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            NEW.team_epoch := NULL;
            RETURN NEW;
        END $body$;
        DROP TRIGGER IF EXISTS harness_end_team_with_scope_trigger ON execution_scopes;
        CREATE TRIGGER harness_end_team_with_scope_trigger BEFORE UPDATE OF autonomous_epoch ON execution_scopes FOR EACH ROW
            WHEN (OLD.autonomous_epoch IS DISTINCT FROM NEW.autonomous_epoch AND OLD.stopped_at IS NOT DISTINCT FROM NEW.stopped_at)
            EXECUTE FUNCTION harness_end_team_with_scope();

        -- The notice of a scheduled job's result (CronDelivery: queued and succeeded in one transaction) is no turn of the agent.
        CREATE OR REPLACE FUNCTION harness_resume_after_stop() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            UPDATE execution_scopes SET stopped_at=NULL, resumed_run_id=NEW.id WHERE id=NEW.execution_scope_id AND stopped_at IS NOT NULL;
            RETURN NULL;
        END $body$;
        DROP TRIGGER IF EXISTS harness_resume_after_stop_trigger ON runs;
        CREATE TRIGGER harness_resume_after_stop_trigger AFTER INSERT ON runs FOR EACH ROW
            WHEN (NEW.status IN ('queued','running') AND (NEW.request_id LIKE '{CronDelivery.NoticeRequestPrefix}%') IS NOT TRUE)
            EXECUTE FUNCTION harness_resume_after_stop();

        {SubagentSchema.ActivationAuthoritySql(voiceDevices: true, stops: true)}

        {SubagentSchema.MovedCommandWaitSql}
        """;

    /// <summary>A person's Stop of an active run; null when it is over already. The caller commits and then signals the run's worker.</summary>
    internal static async Task<RunCancellationMutation?> StopRunAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid owner, Guid run, CancellationToken token)
    {
        var stopped = await RunCancellationPersistence.CancelInTransactionAsync(connection, transaction, owner, run, token,
            suppressAutonomousWakes: true, teamGoesOn: true);
        if (stopped is not null) await SubagentStore.MarkUserStoppedAsync(connection, transaction, owner, run, token);
        return stopped;
    }

    /// <summary>
    /// A person's Stop of a conversation without an active run: it stays quiet, and its timers and job notices are revoked. For a
    /// subagent the caller holds its team's lock. One that waits ends there, and one with a message that would have started it
    /// gets that message in a run that is stopped at once: its parent learns of either through the usual report.
    /// </summary>
    internal static async Task StopIdleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid conversation,
        bool subagent, CancellationToken token)
    {
        if (subagent && await ConversationWakeStore.QueuePendingMessagesAsync(connection, transaction, owner, conversation, token) is { } queued
            && await StopRunAsync(connection, transaction, owner, queued, token) is not null) return;
        await using var command = new NpgsqlCommand($"""
            UPDATE execution_scopes SET autonomous_epoch=autonomous_epoch+1, team_epoch=COALESCE(team_epoch,autonomous_epoch),
                stopped_at=clock_timestamp()
            WHERE owner_user_id=@owner AND conversation_id=@conversation AND kind='ordinary';
            {(subagent ? """
            WITH ended AS (DELETE FROM team_waits WHERE conversation_id=@conversation AND owner_user_id=@owner RETURNING run_id)
            UPDATE subagent_tasks SET ended_waiting=FALSE, reported_at=NULL, cancellation_reason=@reason
            FROM ended WHERE id=ended.run_id AND ended_waiting;
            """ : "")}
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("reason", NpgsqlDbType.Text, SubagentStore.UserStoppedReason);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// Stop all: also every subagent at work below the conversation, at any depth, each as if the person had stopped it. The
    /// conversation itself is stopped by the caller, in the same transaction and before, so no report starts it. The caller holds the team lock.
    /// </summary>
    /// <returns>The stopped subagents' conversations, and those of their runs that a worker may hold.</returns>
    internal static async Task<(IReadOnlyList<Guid> Conversations, IReadOnlyList<Guid> Runs)> StopBelowAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid owner, Guid conversation, CancellationToken token)
    {
        var conversations = new List<Guid>();
        var runs = new List<Guid>();
        foreach (var (member, active) in await SubagentStore.WorkingBelowAsync(connection, transaction, owner, conversation, token))
        {
            conversations.Add(member);
            // A run that ended meanwhile can have left its subagent waiting.
            if (active is { } run && await StopRunAsync(connection, transaction, owner, run, token) is { } stopped)
            {
                if (stopped.StartedAt is not null) runs.Add(run);
            }
            else await StopIdleAsync(connection, transaction, owner, member, subagent: true, token);
        }
        return (conversations, runs);
    }
}
