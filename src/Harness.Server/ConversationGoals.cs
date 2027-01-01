using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>A goal that a command's turn starts or resumes, stored in the transaction that admits the turn.</summary>
internal sealed record ConversationGoalStart(string Text, bool Resumes = false);

/// <summary>
/// The goal the user gave a conversation with <c>/goal</c> (docs/commands.md, Goals). While it is active, a turn that ends without
/// declaring it met or blocked, and that nothing else will continue, is followed by one more: an event that restates the goal and
/// is itself the next working turn. The agent declares the end in the last line of its reply; no other model judges it. A
/// conversation without an active goal gets nothing of this, so its requests are the same as without the feature.
/// </summary>
internal static partial class ConversationGoals
{
    internal const string WakeKind = "goal";
    internal const string NoticeHeader = "[Harness goal]";
    internal const int MaximumCharacters = CommandNames.MaximumArgumentsLength;
    // The goal, the open ledger parts and the rule around them.
    internal const int MaximumNoticeCharacters = MaximumCharacters + 4_000;
    internal const int MaximumReasonCharacters = 1_000;
    internal const int DefaultMaximumFollowUps = 50;
    internal const int HighestMaximumFollowUps = 500;
    // Follow-ups in a row whose turn did nothing: the agent neither works nor says that it is done.
    internal const int MaximumIdleFollowUps = 2;

    internal const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS conversation_goals (
            conversation_id uuid PRIMARY KEY,
            owner_user_id uuid NOT NULL REFERENCES users (id) ON DELETE CASCADE,
            goal text NOT NULL CHECK (char_length(goal) BETWEEN 1 AND 4000),
            status text NOT NULL CHECK (status IN ('active', 'paused', 'met', 'blocked', 'stopped')),
            -- What met it, what blocks it or why it is paused.
            reason text CHECK (char_length(reason) BETWEEN 1 AND 1000),
            -- The turn that was given the goal, or was running when it was set. A rewind past it ends the goal.
            set_run_id uuid NOT NULL,
            -- A run created before this was not given this goal, so it cannot declare it met.
            set_at timestamptz NOT NULL,
            -- Since the goal was set or resumed.
            follow_ups integer NOT NULL DEFAULT 0 CHECK (follow_ups >= 0),
            idle_follow_ups integer NOT NULL DEFAULT 0 CHECK (idle_follow_ups >= 0),
            updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            FOREIGN KEY (conversation_id, owner_user_id) REFERENCES conversations (id, owner_user_id) ON DELETE CASCADE
        );
        -- Schema 78: the unfinished goal that the user's newer one replaced, and the run that told the agent, so that it can take over
        -- to the task ledger what is still wanted (TaskLedgerStatus). Told again when that run did not succeed.
        ALTER TABLE conversation_goals ADD COLUMN IF NOT EXISTS replaced_goal text;
        ALTER TABLE conversation_goals ADD COLUMN IF NOT EXISTS replaced_told_run_id uuid;
        ALTER TABLE runtime_settings ADD COLUMN IF NOT EXISTS goal_maximum_follow_ups integer NOT NULL DEFAULT 50
            CONSTRAINT runtime_settings_goal_follow_ups_check CHECK (goal_maximum_follow_ups BETWEEN 1 AND 500);

        -- Every Stop advances the scope's epoch (ConversationWakeStore.UnsuppressedWakeSql), and only the user resumes the goal.
        CREATE OR REPLACE FUNCTION harness_pause_goal_after_stop() RETURNS trigger LANGUAGE plpgsql AS $goal$
        BEGIN
            UPDATE conversation_goals SET status='paused', reason='Stopped.', updated_at=clock_timestamp()
            WHERE conversation_id=NEW.conversation_id AND status='active';
            RETURN NULL;
        END
        $goal$;
        DROP TRIGGER IF EXISTS execution_scopes_pause_goal ON execution_scopes;
        CREATE TRIGGER execution_scopes_pause_goal AFTER UPDATE OF autonomous_epoch ON execution_scopes FOR EACH ROW
            WHEN (OLD.autonomous_epoch IS DISTINCT FROM NEW.autonomous_epoch) EXECUTE FUNCTION harness_pause_goal_after_stop();

        -- A turn that failed or used up its steps ends without a follow-up, so the goal says why nothing happens. At commit,
        -- when the event of a turn that Harness continues by itself (an interrupted one) is there.
        CREATE OR REPLACE FUNCTION harness_pause_goal_after_run() RETURNS trigger LANGUAGE plpgsql AS $goal$
        BEGIN
            UPDATE conversation_goals SET status='paused', updated_at=clock_timestamp(),
                reason=CASE NEW.status WHEN 'failed' THEN left('The last turn failed: ' || COALESCE(NEW.error, 'no reason was recorded.'), 1000)
                    ELSE 'The last turn reached its step limit.' END
            WHERE conversation_id=NEW.conversation_id AND status='active'
              AND NOT EXISTS (SELECT 1 FROM conversation_wakes WHERE kind='runtime' AND source_id=NEW.id);
            RETURN NULL;
        END
        $goal$;
        DROP TRIGGER IF EXISTS runs_pause_goal ON runs;
        CREATE CONSTRAINT TRIGGER runs_pause_goal AFTER UPDATE OF status ON runs DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
            WHEN (OLD.status IS DISTINCT FROM NEW.status AND (NEW.status='failed' OR (NEW.status='succeeded' AND NEW.stop_reason IS NOT NULL)))
            EXECUTE FUNCTION harness_pause_goal_after_run();
        """;

    // Rewinding past the turn that set the goal, or Clear context, ends it with the history it belongs to. Requires the alias goal.
    internal const string StandsSql = """
        NOT EXISTS (SELECT 1 FROM runs set_by WHERE set_by.id=goal.set_run_id AND set_by.transcript_hidden_by IS NOT NULL)
        AND NOT EXISTS (SELECT 1 FROM execution_scopes cleared WHERE cleared.conversation_id=goal.conversation_id
            AND cleared.kind='ordinary' AND cleared.context_reset_at>=goal.set_at)
        """;

    /// <summary>Whether a goal's event may still be delivered: the goal is active and is the one the event is about. Requires the alias wake.</summary>
    internal const string EventStandsSql = $"""
        EXISTS (SELECT 1 FROM conversation_goals goal WHERE goal.conversation_id=wake.conversation_id AND goal.owner_user_id=wake.owner_user_id
            AND goal.status='active' AND goal.set_at<=wake.created_at AND {StandsSql})
        """;

    /// <summary>The agent has not been told of the goal that this one replaced. Requires the alias goal.</summary>
    internal const string ReplacedUntoldSql = """
        (goal.replaced_goal IS NOT NULL AND NOT EXISTS (SELECT 1 FROM runs told WHERE told.id=goal.replaced_told_run_id
            AND told.status='succeeded' AND told.transcript_hidden_by IS NULL))
        """;

    /// <summary>The user's goal and the unfinished one before it, in their words, while it is or could be worked on; for the ledger tool.</summary>
    internal static async Task<(string Goal, string Status, string? Reason, string? Replaced)?> ReadMainAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, Guid owner, Guid conversation, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT goal.goal, goal.status, goal.reason, goal.replaced_goal FROM conversation_goals goal
            WHERE goal.conversation_id=@conversation AND goal.owner_user_id=@owner AND goal.status IN ('active','paused','blocked') AND {StandsSql};
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? (reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)) : null;
    }

    /// <summary>The run was told of the replaced goal.</summary>
    internal static async Task RecordToldAsync(string connectionString, RunWorker.RunClaim claim, string replaced, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        await using var command = new NpgsqlCommand("""
            UPDATE conversation_goals SET replaced_told_run_id=@run
            WHERE conversation_id=@conversation AND owner_user_id=@owner AND replaced_goal=@replaced;
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("replaced", replaced);
        await command.ExecuteNonQueryAsync(token);
        await ownerDb.CommitAsync(token);
    }

    /// <summary>The goal as the snapshot (docs/api.md) and <c>/goal</c> show it.</summary>
    /// <param name="Waiting">Active, but background work, a subagent or a timer goes on with the conversation first.</param>
    internal sealed record View(string Text, string Status, string? Reason, int FollowUps, int MaximumFollowUps, bool Waiting, DateTime SetAt);

    /// <summary>Null without a goal, or when the user ended it.</summary>
    internal static async Task<View?> ReadViewAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT goal.goal, goal.status, goal.reason, goal.follow_ups, (SELECT goal_maximum_follow_ups FROM runtime_settings),
                goal.status='active' AND {TaskLedgerStore.ResumedElsewhereSql}, goal.set_at
            FROM conversation_goals goal
            WHERE goal.conversation_id=@conversation AND goal.owner_user_id=@owner AND goal.status<>'stopped' AND {StandsSql};
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt32(3), reader.GetInt32(4),
                reader.GetBoolean(5), reader.GetDateTime(6)) : null;
    }

    /// <summary>Makes a goal the conversation's active one from this run on, with its follow-ups counted from here.</summary>
    /// <param name="told">Whether the run's own message gives it the goal; otherwise the event after that run does.</param>
    /// <remarks>An unfinished goal it replaces is kept (replaced_goal) until the agent was told. Of several that it was not told of,
    /// the first is kept: it is the one that was worked on.</remarks>
    internal static async Task StartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid conversation, Guid run,
        ConversationGoalStart goal, bool told, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(goal.Resumes
            ? """
              UPDATE conversation_goals SET status='active', reason=NULL, follow_ups=0, idle_follow_ups=0, updated_at=clock_timestamp()
              WHERE conversation_id=@conversation AND owner_user_id=@owner AND goal=@goal;
              """
            : $"""
              INSERT INTO conversation_goals AS goal(conversation_id, owner_user_id, goal, status, set_run_id, set_at)
              SELECT run.conversation_id, run.owner_user_id, @goal, 'active', run.id, CASE WHEN @told THEN run.created_at ELSE clock_timestamp() END
              FROM runs run WHERE run.id=@run AND run.conversation_id=@conversation AND run.owner_user_id=@owner
              ON CONFLICT (conversation_id) DO UPDATE SET goal=EXCLUDED.goal, status='active', reason=NULL, set_run_id=EXCLUDED.set_run_id,
                  set_at=EXCLUDED.set_at, follow_ups=0, idle_follow_ups=0, updated_at=clock_timestamp(), replaced_told_run_id=NULL,
                  replaced_goal=NULLIF(CASE WHEN NOT ({StandsSql}) THEN NULL WHEN {ReplacedUntoldSql} THEN goal.replaced_goal
                      WHEN goal.status IN ('active','paused','blocked') THEN goal.goal END, EXCLUDED.goal);
              """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("run", run);
        command.Parameters.AddWithValue("goal", goal.Text);
        command.Parameters.AddWithValue("told", told);
        if (await command.ExecuteNonQueryAsync(token) != 1)
            throw new InvalidOperationException("The goal could not be stored: it changed, or its turn no longer exists.");
    }

    /// <summary>Ends or pauses a goal. False when there was none in one of the from states.</summary>
    internal static async Task<bool> SetStatusAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner, Guid conversation,
        string status, string? reason, CancellationToken token, params string[] from)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE conversation_goals SET status=@status, reason=@reason, updated_at=clock_timestamp()
            WHERE conversation_id=@conversation AND owner_user_id=@owner AND status=ANY(@from);
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("status", status);
        command.Parameters.Add("reason", NpgsqlDbType.Text).Value =
            string.IsNullOrWhiteSpace(reason) ? DBNull.Value : TextBounds.Ellipsize(reason, MaximumReasonCharacters);
        command.Parameters.AddWithValue("from", from);
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    /// <summary>
    /// Pauses an active goal after its turn was cancelled without a Stop, in the same transaction: nothing would follow that turn, so
    /// the goal says why. A turn that is already queued goes on with it.
    /// </summary>
    internal static async Task PauseAfterCancelledTurnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid owner,
        Guid conversation, string reason, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE conversation_goals SET status='paused', reason=@reason, updated_at=clock_timestamp()
            WHERE conversation_id=@conversation AND owner_user_id=@owner AND status='active'
              AND NOT EXISTS (SELECT 1 FROM runs WHERE runs.conversation_id=@conversation AND runs.status IN ('queued', 'running'));
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("reason", reason);
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>
    /// What follows a turn that ended with the agent's own final reply, in the transaction that completes it. With an active goal:
    /// the reply's last line ends it, or a limit pauses it, or one event sends the agent on, which also names the open parts of a
    /// coding conversation's task ledger. Nothing is recorded while something else continues the conversation (a waiting message
    /// of the user, an open question, a subagent, a background command, a timer): the turn that starts ends here again. Without an active goal the
    /// ledger's own follow-up applies (<see cref="TaskLedgerStore.ContinueAsync"/>).
    /// </summary>
    internal static async Task FinishTurnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunWorker.RunClaim claim,
        CancellationToken token)
    {
        string text, reply;
        int followUps, idle, maximum;
        bool told, resumedElsewhere, planning;
        await using (var command = new NpgsqlCommand($"""
            SELECT goal.goal, goal.follow_ups, run.created_at>=goal.set_at,
                (SELECT content FROM messages WHERE run_id=run.id AND role='assistant' ORDER BY run_sequence DESC LIMIT 1),
                CASE WHEN EXISTS (SELECT 1 FROM conversation_wakes sent WHERE sent.delivered_run_id=run.id AND sent.kind='goal')
                        AND NOT EXISTS (SELECT 1 FROM tool_executions WHERE run_id=run.id AND status='succeeded')
                    THEN goal.idle_follow_ups+1 ELSE 0 END,
                {TaskLedgerStore.ResumedElsewhereSql},
                EXISTS (SELECT 1 FROM coding_conversations WHERE conversation_id=goal.conversation_id AND mode='plan'),
                (SELECT goal_maximum_follow_ups FROM runtime_settings)
            FROM conversation_goals goal JOIN runs run ON run.id=@run AND run.conversation_id=goal.conversation_id
            WHERE goal.conversation_id=@conversation AND goal.owner_user_id=@owner AND goal.status='active' AND {StandsSql}
            FOR UPDATE OF goal;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("run", claim.Id);
            command.Parameters.AddWithValue("conversation", claim.ConversationId);
            command.Parameters.AddWithValue("owner", claim.OwnerUserId);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
            {
                await reader.DisposeAsync();
                await TaskLedgerStore.ContinueAsync(connection, transaction, claim, token);
                return;
            }
            (text, followUps, told, idle) = (reader.GetString(0), reader.GetInt32(1), reader.GetBoolean(2), reader.GetInt32(4));
            reply = reader.IsDBNull(3) ? "" : reader.GetString(3);
            (resumedElsewhere, planning, maximum) = (reader.GetBoolean(5), reader.GetBoolean(6), reader.GetInt32(7));
        }
        if (told && Declaration(reply) is { } declared)
        {
            await EndAsync(declared.Met ? "met" : "blocked", declared.Detail);
            return;
        }
        if (!resumedElsewhere)
        {
            var pause = planning ? "Plan mode is on. Switch to Build mode, then resume the goal."
                : idle >= MaximumIdleFollowUps ? $"The agent was sent on {MaximumIdleFollowUps} times in a row and did nothing."
                : followUps >= maximum ? $"The agent was sent on {followUps} times and the goal is not met."
                : null;
            if (pause is not null)
            {
                await EndAsync("paused", pause);
                return;
            }
            var parts = await TaskLedgerStore.OpenPartsAsync(connection, transaction, claim, token);
            await TaskLedgerStore.SendOnAsync(connection, transaction, claim, WakeKind, Notice(text, parts, ++followUps, maximum), token);
        }
        await using var count = new NpgsqlCommand("""
            UPDATE conversation_goals SET follow_ups=@sent, idle_follow_ups=@idle, updated_at=clock_timestamp()
            WHERE conversation_id=@conversation AND owner_user_id=@owner;
            """, connection, transaction);
        count.Parameters.AddWithValue("conversation", claim.ConversationId);
        count.Parameters.AddWithValue("owner", claim.OwnerUserId);
        count.Parameters.AddWithValue("sent", followUps);
        count.Parameters.AddWithValue("idle", idle);
        await count.ExecuteNonQueryAsync(token);

        // The completed turn's own notification then tells the user that the goal ended or needs them.
        Task<bool> EndAsync(string status, string? reason) =>
            SetStatusAsync(connection, transaction, claim.OwnerUserId, claim.ConversationId, status, reason, token, "active");
    }

    // One rule for the first message, a resumed goal and every follow-up.
    private const string EndLines = "end your reply with the line \"Goal met: \" followed by what shows it. If only the user can get you further, " +
        "end with the line \"Goal blocked: \" followed by what you need from them.";

    /// <summary>The message of the turn that <c>/goal</c> starts.</summary>
    internal static string TurnText(ConversationGoalStart goal) => CommandTurnText.Compose("goal", "built-in",
        (goal.Resumes ? $"Go on with this goal:\n\n{goal.Text}" : goal.Text) +
        "\n\nWork on this goal until it is met. If a turn ends before that, Harness sends you on. When it is met and you have checked it, " + EndLines);

    // What surrounds the goal in those messages, by which a copy of it is found in the context (TaskLedgerStatus).
    private static readonly string[] TurnParts = TurnText(new("\0")).Split('\0');
    private static readonly string[] ResumeParts = TurnText(new("\0", Resumes: true)).Split('\0');
    private const string NoticeStart = NoticeHeader + "\nThis is the user's current goal:\n\n";

    /// <summary>The goal as the user typed it, when the message is the one that <c>/goal</c> made; else the message itself.</summary>
    internal static string Typed(string message)
    {
        if (message.StartsWith(ResumeParts[0], StringComparison.Ordinal)) return "/goal resume";
        if (!message.StartsWith(TurnParts[0], StringComparison.Ordinal)) return message;
        var end = message.LastIndexOf(TurnParts[1], StringComparison.Ordinal);
        return "/goal " + message[TurnParts[0].Length..(end < 0 ? message.Length : end)];
    }

    /// <summary>Where a message of the context last tells the goal to work on: the text after that point; null when it does not.</summary>
    internal static (int At, bool Whole)? Told(string message, string goal)
    {
        var (at, start) = (-1, "");
        foreach (var opening in new[] { ResumeParts[0], TurnParts[0], NoticeStart })
            if (message.LastIndexOf(opening, StringComparison.Ordinal) is var found && found > at) (at, start) = (found, opening);
        if (at < 0) return null;
        var rest = message.AsSpan(at + start.Length);
        return (at, rest.StartsWith(goal, StringComparison.Ordinal) && rest[goal.Length..].StartsWith("\n\n", StringComparison.Ordinal));
    }

    internal static string Notice(string goal, IReadOnlyList<string> openParts, int number, int maximum) =>
        $"{NoticeStart}{goal}\n\nIf your previous turn met it and you have checked it, {EndLines} " +
        "Otherwise go on with it now." +
        (openParts.Count == 0 ? "" : $"\nThese parts of your task ledger can go on: {TaskLedgerStore.PartList(openParts)}. " +
            "Mark a part done when it is finished and checked, and blocked when it needs the user.") +
        $"\nSent {number} of at most {maximum} times.";

    /// <summary>
    /// What the reply's last line declares, or null. Markdown around it (emphasis, a heading, a quote, a list, code) is ignored.
    /// The reply itself is stored and shown as the agent wrote it.
    /// </summary>
    internal static (bool Met, string? Detail)? Declaration(string reply)
    {
        var lines = reply.Split('\n');
        for (var index = lines.Length - 1; index >= 0; index--)
        {
            var line = lines[index].Trim();
            // The end of a code block or a rule below the line.
            if (line.Length == 0 || line.All(character => character is '`' or '~' or '-' or '*' or '_')) continue;
            if (DeclarationLine().Match(line) is not { Success: true } match) return null;
            var detail = match.Groups["detail"].Value.Trim().TrimEnd('*', '_', '`').TrimEnd();
            return (match.Groups["end"].Value.Equals("met", StringComparison.OrdinalIgnoreCase), detail.Length == 0 ? null : detail);
        }
        return null;
    }

    [GeneratedRegex(@"^[\s>#*_`+-]*goal\s+(?<end>met|blocked)[*_`]*\s*(?::[*_`]*(?<detail>.*)|[.!]?[*_`]*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeclarationLine();
}
