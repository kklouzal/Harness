using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

/// <summary>
/// The ask_user calls that wait for the user, one row each. A call ends only when it is answered or dismissed, when its turn is
/// taken back or deleted, or when the conversation's context is reset; an ordinary message leaves it open. A conversation can
/// have several, oldest first. Its notifications go with it.
/// </summary>
internal static partial class PendingUserQuestionStore
{
    /// <summary>
    /// Unanswered calls one conversation can have. A person reads and answers them, so this is far above any use; it bounds what
    /// a job that asks at every run, or an agent that asks again and again, can pile up. At the bound a call is refused with
    /// <see cref="TooMany"/>, which the agent can act on.
    /// </summary>
    internal const int MaxOpenCalls = 20;

    // What a turn's own input says about the questions still open (NoticeAsync), and what of each it repeats.
    private const int NoticePrompts = 3;
    private const int NoticePromptCharacters = 160;

    internal static readonly string TooMany =
        $"ask_user was not run: {MaxOpenCalls} earlier ask_user calls in this conversation still wait for an answer. " +
        "Do not ask more until the user has answered some of them.";

    /// <summary>
    /// Schema 66: a row per unanswered call instead of one per conversation, and the answers a channel has collected for a call.
    /// Repeatable. The queue's part of the step, that an open question holds no message, is in RunSteeringStore.QueueSchemaSql.
    /// </summary>
    internal const string SchemaSql = """
        ALTER TABLE pending_user_questions ADD COLUMN IF NOT EXISTS channel_answers jsonb NOT NULL DEFAULT '[]'::jsonb;
        DO $open_questions$ BEGIN
            IF EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='pending_user_questions'::regclass AND contype='p'
                AND pg_get_constraintdef(oid)='PRIMARY KEY (conversation_id)') THEN
                ALTER TABLE pending_user_questions DROP CONSTRAINT pending_user_questions_pkey;
                ALTER TABLE pending_user_questions DROP CONSTRAINT IF EXISTS pending_user_questions_tool_execution_id_key;
                ALTER TABLE pending_user_questions ADD CONSTRAINT pending_user_questions_pkey PRIMARY KEY (tool_execution_id);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='pending_user_questions'::regclass
                AND conname='pending_user_questions_channel_answers_check') THEN
                ALTER TABLE pending_user_questions ADD CONSTRAINT pending_user_questions_channel_answers_check
                    CHECK (jsonb_typeof(channel_answers)='array' AND jsonb_array_length(channel_answers)<96);
            END IF;
        END $open_questions$;
        CREATE INDEX IF NOT EXISTS pending_user_questions_conversation_idx
            ON pending_user_questions (conversation_id, created_at, tool_execution_id);

        -- The card of a question that is no longer open is retired (ChannelMcpElicitationCardWorker), as an MCP request's is.
        -- One sent before this step was closed by any message, so it is only marked: nobody waits at it.
        DO $question_cards$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='channel_outbox'::regclass
                AND conname='channel_outbox_elicitation_retirement_check' AND pg_get_constraintdef(oid) LIKE '%kind%') THEN
                ALTER TABLE channel_outbox DROP CONSTRAINT channel_outbox_elicitation_retirement_check;
                ALTER TABLE channel_outbox ADD CONSTRAINT channel_outbox_elicitation_retirement_check
                    CHECK (elicitation_retirement_attempts >= 0
                        AND (elicitation_retirement_error IS NULL OR char_length(elicitation_retirement_error) <= 1000)
                        AND (source_elicitation_id IS NOT NULL OR COALESCE(presentation->>'kind'='question', FALSE)
                            OR (elicitation_retired_at IS NULL
                                AND elicitation_retirement_attempts = 0 AND elicitation_retirement_error IS NULL)));
                UPDATE channel_outbox SET elicitation_retired_at=clock_timestamp()
                WHERE source_elicitation_id IS NULL AND presentation->>'kind'='question' AND status='sent'
                  AND NOT EXISTS (SELECT 1 FROM pending_user_questions question
                      WHERE replace(question.tool_execution_id::text, '-', '')=channel_outbox.presentation->'question'->>'id');
            END IF;
        END $question_cards$;
        CREATE INDEX IF NOT EXISTS channel_outbox_question_retirement_idx
            ON channel_outbox (owner_user_id, created_at, id)
            WHERE source_elicitation_id IS NULL AND elicitation_retired_at IS NULL AND presentation->>'kind' = 'question';
        """;

    internal static async Task AddAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunWorker.RunClaim claim,
        Guid executionId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO pending_user_questions (
                conversation_id, owner_user_id, run_id, tool_execution_id)
            SELECT conversation_id, owner_user_id, run_id, id
            FROM tool_executions
            WHERE id=@execution AND run_id=@run AND owner_user_id=@owner AND conversation_id=@conversation
              AND provider_tool_name='ask_user' AND status='succeeded';
            """, connection, transaction);
        command.Parameters.AddWithValue("execution", executionId);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        command.Parameters.AddWithValue("conversation", claim.ConversationId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new InvalidOperationException("The completed ask_user call could not be made pending.");
    }

    /// <summary>
    /// Ends one call (<paramref name="executionId"/>), or every call of one execution scope of the conversation, with their
    /// notifications. False when there was none.
    /// </summary>
    internal static async Task<bool> ClearAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ownerUserId,
        Guid conversationId,
        Guid? executionId,
        CancellationToken cancellationToken,
        Guid? executionScopeId = null)
    {
        if (executionId is null == executionScopeId is null)
            throw new ArgumentException("Name one question or one execution scope.", nameof(executionId));
        const string sql = """
            WITH cleared AS (
                DELETE FROM pending_user_questions
                WHERE owner_user_id=@owner AND conversation_id=@conversation
                  AND (@execution IS NULL OR tool_execution_id=@execution)
                  AND (@scope IS NULL OR EXISTS (SELECT 1 FROM runs r
                      WHERE r.id=pending_user_questions.run_id AND r.execution_scope_id=@scope))
                RETURNING tool_execution_id
            ), discarded_notifications AS (
                DELETE FROM user_notification_events event USING cleared
                WHERE event.owner_user_id=@owner
                  AND event.question_execution_id=cleared.tool_execution_id
            )
            SELECT EXISTS (SELECT 1 FROM cleared);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.Add("scope", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)executionScopeId ?? DBNull.Value;
        command.Parameters.Add("execution", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)executionId ?? DBNull.Value;
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>Whether the conversation has as many open calls as it may.</summary>
    internal static async Task<bool> IsFullAsync(string connectionString, Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(connectionString, ownerUserId, cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) >= @maximum FROM pending_user_questions WHERE conversation_id=@conversation AND owner_user_id=@owner",
            ownerDb.Connection);
        command.Parameters.AddWithValue("maximum", MaxOpenCalls);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// What a run's input says about the calls of its own context that are still open, or null. Without it the agent would read
    /// its question followed by a message that is no answer, and either ask again or take that message for the answer. It is part
    /// of the new turn's status (or, for a native agent, of its input), recorded with it, so nothing that was sent before
    /// changes.
    /// </summary>
    internal static async Task<string?> NoticeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, RunWorker.RunClaim claim,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT tool.provider_arguments_json
            FROM runs current
            JOIN pending_user_questions question ON question.conversation_id=current.conversation_id
                AND question.owner_user_id=current.owner_user_id
            JOIN runs asking ON asking.id=question.run_id AND asking.execution_scope_id=current.execution_scope_id
            JOIN tool_executions tool ON tool.id=question.tool_execution_id
            WHERE current.id=@run AND current.owner_user_id=@owner
            ORDER BY question.created_at, question.tool_execution_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("run", claim.Id);
        command.Parameters.AddWithValue("owner", claim.OwnerUserId);
        var prompts = new List<string>();
        var more = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(0) || !AskUserTool.TryParseArguments(reader.GetString(0), out var arguments, out _)) continue;
            foreach (var question in arguments!.Questions)
                if (prompts.Count < NoticePrompts) prompts.Add(question.Prompt);
                else more++;
        }
        return Notice(prompts, more);
    }

    internal static string? Notice(IReadOnlyList<string> prompts, int more)
    {
        if (prompts.Count == 0) return null;
        // The status is delimited by bracketed markers, so what the agent once wrote brings none into it.
        var quoted = prompts.Select(prompt => '"' + UserQuestionAnswers.OneLine(prompt, NoticePromptCharacters).Replace('[', '(').Replace(']', ')') + '"');
        return $"Your ask_user questions still open: {string.Join("; ", quoted)}{(more > 0 ? $"; and {more} more" : "")}. " +
            "The user can still answer them: do not ask them again, and take a message for an answer only if it is one.";
    }

    /// <summary>A <see cref="NoticeAsync"/> as a native agent reads it, with its input: it gets no status.</summary>
    internal static string InputBlock(string notice) => $"[Harness open questions]\n{notice}\n[/Harness open questions]";
}

/// <summary>
/// The user message that answers an ask_user call (docs/api.md#answering-a-question). The web composes the same text
/// (web/src/askUser.ts); tests/Harness.Server.Tests/Fixtures/user-question-answers.json holds what both must produce.
/// </summary>
internal static partial class UserQuestionAnswers
{
    /// <summary>What a skipped question's answer reads.</summary>
    internal const string Skipped = "(skipped)";

    // A question is repeated for the reader, not for the record: the call has it in full.
    private static readonly int[] PromptCharacters = [200, 120, 60, 0];

    /// <summary>One answer in words: the chosen labels, the typed text, or both.</summary>
    internal static string? Text(IReadOnlyList<string> labels, string? typed) =>
        labels.Count == 0 ? typed : string.Join("; ", labels) + (typed is null ? "" : "; also: " + typed);

    /// <summary>
    /// Pairs each question with its answer (null: skipped): "Q: … / A: …" for one, numbered for several. The further lines of an
    /// answer are indented, so that none of them reads as another question's answer. Long questions are repeated shorter, and at
    /// last not at all, when the message would exceed <paramref name="maximum"/> characters; null when the answers alone do.
    /// </summary>
    internal static string? Compose(IReadOnlyList<string> prompts, IReadOnlyList<string?> answers, int maximum = FeatureEndpoints.MaxMessageLength)
    {
        if (prompts.Count == 0 || prompts.Count != answers.Count) throw new ArgumentException("Each question has one answer.", nameof(answers));
        foreach (var characters in PromptCharacters)
        {
            var text = new StringBuilder();
            for (var index = 0; index < prompts.Count; index++)
            {
                var number = prompts.Count == 1 ? "" : (index + 1).ToString(CultureInfo.InvariantCulture);
                if (text.Length > 0) text.Append('\n');
                if (characters > 0) text.Append('Q').Append(number).Append(": ").Append(OneLine(prompts[index], characters)).Append('\n');
                text.Append('A').Append(number).Append(": ").Append((answers[index] ?? Skipped).Replace("\n", "\n  ", StringComparison.Ordinal));
            }
            if (text.Length <= maximum) return text.ToString();
        }
        return null;
    }

    internal static string OneLine(string text, int maximum) => TextBounds.Ellipsize(Whitespace().Replace(text, " ").Trim(), maximum);

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();
}
