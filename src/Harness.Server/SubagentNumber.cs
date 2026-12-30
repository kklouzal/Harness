using Npgsql;

/// <summary>
/// How many subagents the user wants at work at the same time (docs/execution.md#the-number-of-subagents): one number on the agent,
/// the default of its conversations, and one on a conversation, which wins. <see cref="Automatic"/> leaves it to the agent, 0 has
/// it work alone, and 1 to <see cref="Maximum"/> is the number the agent plans with and cannot go beyond.
/// <para>What counts is every subagent below the conversation, at any depth, that is at work: starting, running or waiting. The user
/// limits what works, and is paid for, at once; one that its parent's subagent created is no cheaper. Only starting more work
/// is refused (<see cref="Room"/>): lowering the number stops nobody.</para>
/// <para>The system prompt keeps the number its context window began with (execution_scopes.prompt_subagent_number), so a change
/// never makes the provider read the context again. The changed number reaches the model as a notice at the next turn's input
/// (<see cref="Notice"/>, a runtime frame), and the prompt takes it when the window is replaced, as by a compaction.</para>
/// </summary>
internal static class SubagentNumber
{
    internal const int Automatic = -1;
    internal const int Maximum = 32;
    internal const string Error = "The number of subagents must be -1 (automatic), 0 (none) or a whole number up to 32.";

    internal static bool IsValid(int number) => number is >= Automatic and <= Maximum;

    // A scope that exists when the column arrives has sent a prompt without a number: it keeps that one until its window is replaced.
    internal const string SchemaSql = """
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS subagent_number smallint NOT NULL DEFAULT -1
            CONSTRAINT agents_subagent_number_check CHECK (subagent_number BETWEEN -1 AND 32);
        ALTER TABLE conversations ADD COLUMN IF NOT EXISTS subagent_number smallint
            CONSTRAINT conversations_subagent_number_check CHECK (subagent_number BETWEEN -1 AND 32);
        ALTER TABLE execution_scopes ADD COLUMN IF NOT EXISTS prompt_subagent_number smallint DEFAULT -1;
        ALTER TABLE execution_scopes ALTER COLUMN prompt_subagent_number DROP DEFAULT;

        CREATE OR REPLACE FUNCTION harness_new_window_subagent_number() RETURNS trigger LANGUAGE plpgsql AS $body$
        BEGIN
            NEW.prompt_subagent_number := NULL;
            RETURN NEW;
        END $body$;
        CREATE OR REPLACE TRIGGER execution_scopes_window_subagent_number BEFORE UPDATE OF active_compaction_id ON execution_scopes
            FOR EACH ROW WHEN (OLD.active_compaction_id IS DISTINCT FROM NEW.active_compaction_id)
            EXECUTE FUNCTION harness_new_window_subagent_number();

        -- The notices, one table per frame kind like ssh_frames; state_key is the number.
        CREATE TABLE IF NOT EXISTS subagent_number_frames (
            scope_id uuid NOT NULL REFERENCES execution_scopes(id) ON DELETE CASCADE,
            window_key text NOT NULL,
            anchor_message_id uuid NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
            run_id uuid NOT NULL REFERENCES runs(id) ON DELETE CASCADE,
            state_key text NOT NULL,
            content text NOT NULL CHECK(char_length(content) BETWEEN 1 AND 8192),
            created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(scope_id,window_key,anchor_message_id)
        );
        CREATE INDEX IF NOT EXISTS subagent_number_frames_anchor_idx ON subagent_number_frames(anchor_message_id);
        CREATE INDEX IF NOT EXISTS subagent_number_frames_run_idx ON subagent_number_frames(run_id);
        """;

    /// <summary>The number that applies to a team, by its main conversation.</summary>
    private const string CurrentSql = """
        SELECT COALESCE(c.subagent_number,a.subagent_number) FROM conversations c JOIN agents a ON a.id=c.agent_id WHERE c.id=@team
        """;

    internal static async Task<int> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid team, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(CurrentSql, connection, transaction);
        command.Parameters.AddWithValue("team", team);
        return await command.ExecuteScalarAsync(token) is short number ? number : Automatic;
    }

    /// <summary>
    /// The numbers of a prompt: the one the context window began with, which its system prompt keeps, and the one that applies
    /// now. Recorded: the window has begun; otherwise this prompt begins it, with the current number.
    /// </summary>
    internal sealed record State(int InPrompt, int Current, bool Recorded);

    /// <summary>
    /// The numbers of the conversation's prompt in the scope of <paramref name="runId"/> (null: the conversation's own). Null
    /// for a subagent, whose main conversation has the number, and when the subagent tool is switched off.
    /// </summary>
    internal static async Task<State?> LoadAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid owner, Guid conversation,
        Guid? runId, CancellationToken token)
    {
        State state;
        await using (var command = new NpgsqlCommand($"""
            SELECT ({CurrentSql}),scope.prompt_subagent_number FROM execution_scopes scope
            WHERE scope.id={ExecutionScopes.ContextSelectionSql} AND NOT EXISTS (SELECT 1 FROM team_members WHERE conversation_id=@team);
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("team", conversation);
            command.Parameters.AddWithValue("conversation_id", conversation);
            command.Parameters.AddWithValue("owner_user_id", owner);
            command.Parameters.AddWithValue("scope_run", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)runId ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token) || reader.IsDBNull(0)) return null;
            var current = reader.GetInt16(0);
            state = new(reader.IsDBNull(1) ? current : reader.GetInt16(1), current, !reader.IsDBNull(1));
        }
        return state is { InPrompt: Automatic, Current: Automatic }
            || !(await ChannelToolSwitches.ReadSnapshotAsync(connection, transaction, owner, conversation, runId, token)).Contains(SubagentTools.SubagentName)
            ? state : null;
    }

    /// <summary>The run sends its window's first prompt, with <paramref name="number"/> in it.</summary>
    internal static async Task RecordPromptAsync(string connectionString, RunWorker.RunClaim claim, Guid scope, int number, CancellationToken token)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, claim.OwnerUserId, token);
        await using var command = new NpgsqlCommand($"""
            UPDATE execution_scopes scope SET prompt_subagent_number=@number FROM runs run
            WHERE scope.id=@scope AND scope.owner_user_id=@owner AND scope.prompt_subagent_number IS NULL
              AND run.id=@run AND run.owner_user_id=@owner AND run.execution_scope_id=scope.id AND {RunWorker.ExecutionAuthoritySql};
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("number", (short)number);
        command.Parameters.AddWithValue("scope", scope);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("run", claim.Id);
        await command.ExecuteNonQueryAsync(token);
        await ownerDb.CommitAsync(token);
    }

    /// <summary>The conversation's own number; null while the agent's applies.</summary>
    internal static async Task<int?> ReadOwnAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, Guid conversation,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("SELECT subagent_number FROM conversations WHERE id=@conversation", connection, transaction);
        command.Parameters.AddWithValue("conversation", conversation);
        return await command.ExecuteScalarAsync(token) is short number ? number : null;
    }

    internal sealed record SaveRequest(int? Number);

    /// <summary>Sets the conversation's own number (null: the agent's applies), while a turn runs too.</summary>
    internal static async Task<IResult> SaveAsync(Guid conversationId, SaveRequest request, IConfiguration configuration,
        CurrentIdentity identity, AssistantDeltaBroadcaster deltaBroadcaster, CancellationToken token)
    {
        if (request.Number is { } number && !IsValid(number)) return Results.BadRequest(new { error = Error });
        await using var ownerDb = await OwnerDb.ScopeAsync(configuration.GetConnectionString("Postgres")!, identity.User.Id, token);
        await using var command = new NpgsqlCommand("""
            WITH known AS (
                SELECT c.id,EXISTS (SELECT 1 FROM team_members m WHERE m.conversation_id=c.id) AS member
                FROM conversations c WHERE c.id=@conversation AND c.owner_user_id=@owner
            ), saved AS (
                UPDATE conversations c SET subagent_number=@number FROM known WHERE c.id=known.id AND NOT known.member)
            SELECT member FROM known;
            """, ownerDb.Connection, ownerDb.Transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", identity.User.Id);
        command.Parameters.Add("number", NpgsqlTypes.NpgsqlDbType.Smallint).Value = (object?)(short?)request.Number ?? DBNull.Value;
        if (await command.ExecuteScalarAsync(token) is not bool member) return ApiErrors.NotFound("conversation");
        if (member) return Results.Conflict(new { error = "This is a subagent's conversation. Set the number in its main conversation." });
        await ownerDb.CommitAsync(token);
        deltaBroadcaster.NotifyDurableStateChanged(identity.User.Id, conversationId);
        return Results.NoContent();
    }

    // ---- What the model reads ----

    /// <summary>The user's number as one sentence; none when it is automatic.</summary>
    internal static string? Sentence(int number) => number switch
    {
        Automatic => null,
        0 => "The user wants no subagents here: do all the work yourself.",
        1 => "The user wants at most one subagent at work at a time.",
        _ => $"The user wants at most {number} subagents at work at the same time."
    };

    private const string NoticeOpen = "[Harness subagents]", NoticeClose = "[/Harness subagents]";

    /// <summary>
    /// The notice at a turn's input when the number is not the one <paramref name="said"/> last in this window. A coding
    /// conversation's main agent is the lead unless the number is 0: the notice says when that ends and when it applies again, and brings
    /// the role itself (<paramref name="role"/>) when this window's prompt was made without it.
    /// </summary>
    internal static string Notice(State number, int said, string? role)
    {
        var text = number.Current == Automatic
            ? "The user no longer sets a number of subagents: you decide how many are at work at the same time."
            : Sentence(number.Current) + (number.Current == 0
                ? $"{(role is null ? "" : " You are not the lead now.")} Subagents that are already at work go on, and their reports still reach you."
                : " This replaces what was said before; subagents that are already at work go on.");
        if (role is not null && said == 0) text += number.InPrompt == 0 ? "\n" + role.TrimEnd() : " Your role as the lead applies again.";
        return $"{NoticeOpen}\n{text}\n{NoticeClose}";
    }

    // ---- Starting work ----

    /// <summary>
    /// A team's room under the user's number, read under the team lock when it decides (<see cref="SubagentStore.LockTeamAsync"/>).
    /// </summary>
    internal sealed class Room(int number, IReadOnlyList<string> working)
    {
        private int _free = number == Automatic ? int.MaxValue : number - working.Count;

        internal int Number => number;

        internal bool Works(string handle) => working.Contains(handle);

        /// <summary>Takes a place for a subagent that is to start or go on with more work; false when there is none.</summary>
        internal bool TryTake()
        {
            if (_free <= 0) return false;
            _free--;
            return true;
        }

        /// <summary>Why a subagent cannot start now, with what to do instead.</summary>
        internal string Refusal => number == 0
            ? "The user wants no subagents in this conversation, so nothing was created. Do the work yourself."
            : $"{Reached} Nothing was created. Do this part yourself, or give it to one of them with subagent send when it has finished.";

        /// <summary>Why a finished subagent does not go on now.</summary>
        internal string NotSent => number == 0
            ? "the user wants no subagents in this conversation: do the work yourself"
            : $"it has finished, and the user wants at most {number} at work at the same time: send again when one of the others has finished";

        private string Reached => (number == 1 ? "The user wants at most one subagent at work at a time, and " :
            $"The user wants at most {number} subagents at work at the same time, and ") +
            (working.Count == 1 ? $"{working[0]} is at work." : $"{working.Count} are at work: {string.Join(", ", working)}.");
    }
}
