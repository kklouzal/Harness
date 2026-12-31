using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// ask_user questions in channels (docs/channels.md#answering-a-question). A call's questions are shown one after the other, each
/// once the one before it is answered; the answers so far wait in pending_user_questions.channel_answers, and the last one starts
/// the turn that carries them all. No other message ends a question, so what counts as an answer must be plain to the person who
/// writes it: a control of the question's card, a reply to its message, or a choice's number or label or "skip" as the next message
/// after the card, while it is the only question open at its address (a request for input or approval counts too). In voice, where
/// nothing of that exists, it is what is said right after the question.
/// </summary>
internal static partial class ChannelQuestions
{
    /// <summary>What a typed answer or the card's Skip control says to leave out one of several questions.</summary>
    internal const string Skip = "skip";
    internal const string AnsweredDisposition = "question_answered";
    internal const string Closed = "Question closed";

    /// <summary>
    /// What a message is to the open questions: nothing; the answer that ends <see cref="Call"/>, whose turn reads
    /// <see cref="Content"/> (null: the message as it was sent); or settled here with <see cref="Settled"/>.
    /// </summary>
    internal sealed record Resolution(Guid? Call = null, string? Content = null, ChannelMcpElicitations.Answer? Settled = null)
    {
        internal static readonly Resolution None = new();
    }

    private sealed record Given(string? Answer, string? By);

    // Here: it was asked in the address the message came from. Latest: no run came after it in its context.
    private sealed record OpenCall(Guid Id, AskUserTool.Arguments Arguments, IReadOnlyList<Given> Answers, bool Here, bool Latest)
    {
        internal int Index => Answers.Count;
        internal AskUserTool.Question Current => Arguments.Questions[Index];
        internal Guid CurrentId => AskUserTool.QuestionId(Id, Index);
        internal bool Several => Arguments.Questions.Count > 1;
    }

    /// <summary>The message that shows one question of a call: a card, and its text for a channel without cards.</summary>
    internal static ChannelOutboxStore.ChannelPresentationProjection Present(Guid call, AskUserTool.Arguments arguments, int index,
        IReadOnlyList<ChannelPresentationMetric>? metrics = null, string? footer = null)
    {
        var question = AskUserTool.ToChannelQuestions(call, arguments)[index];
        var several = arguments.Questions.Count > 1;
        var title = several ? $"Question {index + 1} of {arguments.Questions.Count}" : "Harness question";
        if (several) question = question with { AllowSkip = true };
        return new((several ? title + "\n\n" : "") + ChannelPresentationContract.QuestionFallback(question, channelMessage: true),
            new(ChannelPresentationKind.Question, title,
                TextBounds.Ellipsize(question.Prompt.Split('\n', 2)[0].Trim(), ChannelPresentationContract.MaxSummaryCharacters), [],
                metrics, ChannelPresentationTone.Informational, question, footer));
    }

    /// <summary>
    /// What an inbound text message of an authorized route is to the questions of its conversation. An answer to one of several
    /// questions that is not the last is recorded here, in one transaction with the event's finish and the next question.
    /// </summary>
    internal static async Task<Resolution> ResolveAsync(string connectionString, ChannelInboundReceipt receipt, Guid conversationId,
        CancellationToken token)
    {
        if (receipt.Kind != "message" || receipt.ChannelMode != "text" || receipt.Content is not { } content
            || receipt.QuestionId is null && string.IsNullOrWhiteSpace(content)) return Resolution.None;
        await using var ownerDb = await OwnerDb.BeginAsync(connectionString, receipt.OwnerUserId, token);
        var (connection, transaction) = (ownerDb.Connection, ownerDb.Transaction);
        var open = await ReadOpenAsync(connection, transaction, receipt, conversationId, token);
        OpenCall? call;
        Given? given;
        if (receipt.QuestionId is { } asked)
        {
            call = open.FirstOrDefault(candidate => candidate.CurrentId == asked);
            if (call is null)
                return new(Settled: new(ChannelMcpElicitations.AnswerOutcome.Reply, "ignored", "stale_question",
                    "That Harness question is no longer pending. Please use the current conversation instead."));
            given = Read(call, content, typed: true);
        }
        else if (open.Count == 0) return Resolution.None;
        else if (receipt.RepliedTo is { } reply)
        {
            call = await RepliedToAsync(connection, transaction, receipt, open, reply.NativeMessageId, token);
            given = call is null ? null : Read(call, content, typed: true);
        }
        else
        {
            // Without a control or a reply only a choice is unmistakable, and only while one question can be meant (a request
            // for input or approval of the running turn, ChannelMcpElicitations, included) and nothing was written in between.
            call = receipt.Attachments.Count == 0 && open.Where(candidate => candidate.Here).ToArray() is [var only] ? only : null;
            given = call is null ? null : Read(call, content, typed: false);
            if (given is not null && (await ChannelMcpElicitations.PendingHereAsync(connection, transaction, receipt, token)
                    || !await FollowsCardAsync(connection, transaction, receipt, call!.CurrentId, token)))
                given = null;
        }
        if (call is null || given is null) return Resolution.None;
        var questions = call.Arguments.Questions;
        var last = call.Index == questions.Count - 1;
        // Files belong to a turn, so with files only the last answer is one.
        if (!last && receipt.Attachments.Count > 0) return Resolution.None;
        var by = await SenderLabelAsync(connection, transaction, receipt, token);
        var answers = call.Answers.Append(given with { By = by }).ToArray();
        var composed = UserQuestionAnswers.Compose([.. questions.Select(question => question.Prompt)],
            [.. answers.Select(answer => Attributed(answer, by)), .. Enumerable.Repeat<string?>(null, questions.Count - answers.Length)]);
        if (composed is null)
            return Reply(call.Several ? "This answer is too long together with the others. Send a shorter one." : "This answer is too long. Send a shorter one.",
                "failed", "question_answer_too_long", ChannelPresentationTone.Error);
        if (last && answers.Any(answer => answer.Answer is not null))
            return new(call.Id, call.Several || !call.Latest ? composed : null);

        // Skipping every question of a call says nothing to the agent: it is the person's way to dismiss it here.
        var next = last ? new("You skipped every question, so nothing was sent.", Notice("You skipped every question, so nothing was sent.", ChannelPresentationTone.Informational))
            : Present(call.Id, call.Arguments, call.Index + 1);
        var finished = await ChannelInboxStore.FinishWithResponseAsync(connection, transaction, receipt, "admitted", AnsweredDisposition,
            next.Content, next.Presentation, token);
        if (finished is true && !(last
                ? await PendingUserQuestionStore.ClearAsync(connection, transaction, receipt.OwnerUserId, conversationId, call.Id, token)
                : await RecordAsync(connection, transaction, call, answers[^1], token)))
        {
            // Answered or dismissed elsewhere since it was read: the message is read again against what is open now.
            await transaction.RollbackAsync(token);
            return new(Settled: new(ChannelMcpElicitations.AnswerOutcome.Requeue));
        }
        await transaction.CommitAsync(token);
        return new(Settled: new(ChannelMcpElicitations.AnswerOutcome.Finished, Finished: finished));
    }

    /// <summary>
    /// The call that a voice utterance answers: asked in this voice channel, with no run after it. It is locked, so nothing else
    /// answers it before the utterance's turn does.
    /// </summary>
    internal static async Task<Guid?> SpokenAnswerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt, Guid conversationId, CancellationToken token)
    {
        // What was said before the question, and waited for the run that then asked it, answers nothing.
        await using var command = new NpgsqlCommand($"""
            SELECT question.tool_execution_id {OpenCallsSql}
              AND asked.channel_mode='voice' AND {HereSql} AND {LatestSql}
              AND question.created_at < (SELECT said.created_at FROM channel_inbound_events said WHERE said.id=@event)
            ORDER BY question.created_at DESC, question.tool_execution_id LIMIT 1 FOR UPDATE OF question;
            """, connection, transaction);
        AddAddress(command, receipt, conversationId);
        command.Parameters.AddWithValue("event", receipt.Id);
        return await command.ExecuteScalarAsync(token) as Guid?;
    }

    /// <summary>Whether a question asked where a message came from is open.</summary>
    internal static async Task<bool> OpenHereAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ChannelInboundReceipt receipt,
        Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"SELECT EXISTS (SELECT 1 {OpenCallsSql} AND {HereSql});", connection, transaction);
        AddAddress(command, receipt, conversationId);
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }

    /// <summary>The questions of an owner that a card may still ask: the current one of each open call.</summary>
    internal static async Task<IReadOnlySet<string>> OpenQuestionIdsAsync(NpgsqlConnection connection, Guid owner, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "SELECT tool_execution_id, jsonb_array_length(channel_answers) FROM pending_user_questions WHERE owner_user_id=@owner", connection);
        command.Parameters.AddWithValue("owner", owner);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ids.Add(AskUserTool.QuestionId(reader.GetGuid(0), reader.GetInt32(1)).ToString("N"));
        return ids;
    }

    /// <summary>
    /// The answer in a message's words, or null when it is none. Labels, their numbers and "skip" are recognized first; any other
    /// text is an answer only when the message names its question (<paramref name="typed"/>).
    /// </summary>
    private static Given? Read(OpenCall call, string content, bool typed)
    {
        var text = content.Trim();
        if (call.Several && string.Equals(text, Skip, StringComparison.OrdinalIgnoreCase)) return new(null, null);
        if (Chosen(call.Current, text) is { } labels && (typed || !IsOtherNumber(call.Current, text, labels)))
            return new(UserQuestionAnswers.Text(labels, null), null);
        return typed && text.Length > 0 ? new(text, null) : null;
    }

    // "2" can be the label of one choice and the number of another: in a message of its own it is neither.
    private static bool IsOtherNumber(AskUserTool.Question question, string text, IReadOnlyList<string> labels) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1
        && number <= question.Choices.Count && question.Choices[number - 1].Label != labels[0];

    /// <summary>
    /// The choices that a text names: one label, or numbers of the list, as many as the question takes. A card's selection comes
    /// as its labels, cut as the card shows them, or as the numbers when the card could not be read again.
    /// </summary>
    internal static IReadOnlyList<string>? Chosen(AskUserTool.Question question, string text)
    {
        if (question.Choices.Count == 0) return null;
        if (question.AllowMultiple && text.StartsWith(SelectionPrefix, StringComparison.Ordinal))
        {
            var rest = text[SelectionPrefix.Length..] + "; ";
            var selected = new HashSet<string>(StringComparer.Ordinal);
            while (question.Choices.Where(choice => rest.StartsWith(Shown(choice.Label) + "; ", StringComparison.Ordinal))
                       .MaxBy(choice => choice.Label.Length) is { } next && selected.Add(next.Label))
                rest = rest[(Shown(next.Label).Length + 2)..];
            if (rest.Length == 0) return [.. question.Choices.Select(choice => choice.Label).Where(selected.Contains)];
        }
        var named = question.Choices.Where(choice => string.Equals(choice.Label, text, StringComparison.OrdinalIgnoreCase)
            || string.Equals(Shown(choice.Label), text, StringComparison.Ordinal)).ToArray();
        if (named.Length > 1) named = [.. named.Where(choice => choice.Label == text)];
        if (named is [var only]) return [only.Label];
        if (!Numbers().IsMatch(text)) return null;
        var numbers = Digits().Matches(text).Select(match => int.Parse(match.Value, CultureInfo.InvariantCulture)).Distinct().ToArray();
        return numbers.Length > 1 && !question.AllowMultiple || numbers.Any(number => number < 1 || number > question.Choices.Count) ? null
            : [.. numbers.Order().Select(number => question.Choices[number - 1].Label)];
    }

    // How a card names several selected choices (questionSelectionContent in the Cloak bridge).
    private const string SelectionPrefix = "Selected options: ";
    private static string Shown(string label) => TextBounds.Ellipsize(label, ChannelMcpElicitations.MaxChoiceLabelCharacters);

    // The turn names who gave the last answer (ChannelSenderLabel); in a channel of several people another one's names its own.
    private static string? Attributed(Given given, string by) =>
        given.Answer is { } answer && !string.IsNullOrEmpty(given.By) && given.By != by ? $"{answer} (answered by {given.By})" : given.Answer;

    private static async Task<string> SenderLabelAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT binding.multi_user, allowed.display_name FROM channel_bindings binding
            LEFT JOIN channel_allowed_users allowed ON allowed.binding_id=binding.id AND allowed.owner_user_id=binding.owner_user_id
                AND allowed.native_user_id=@user
            WHERE binding.id=@binding AND binding.owner_user_id=@owner;
            """, connection, transaction);
        command.Parameters.AddWithValue("user", receipt.NativeUserId);
        command.Parameters.Add("binding", NpgsqlDbType.Uuid).Value = (object?)receipt.BindingId ?? DBNull.Value;
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        await using var reader = await command.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token)
            ? ChannelSenderLabel.Decide(reader.GetBoolean(0), receipt.NativeUserDisplayName, receipt.NativeUserName,
                reader.IsDBNull(1) ? null : reader.GetString(1))
            : ChannelSenderLabel.Unlabelled;
    }

    // Only the answer to the question that is still next is recorded.
    private static async Task<bool> RecordAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, OpenCall call, Given given,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            UPDATE pending_user_questions SET channel_answers=channel_answers || jsonb_build_array(@given)
            WHERE tool_execution_id=@call AND jsonb_array_length(channel_answers)=@index;
            """, connection, transaction);
        command.Parameters.AddWithValue("call", call.Id);
        command.Parameters.AddWithValue("index", call.Index);
        command.Parameters.Add("given", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(given, JsonSerializerOptions.Web);
        return await command.ExecuteNonQueryAsync(token) == 1;
    }

    private const string OpenCallsSql = """
        FROM pending_user_questions question
        JOIN tool_executions tool ON tool.id=question.tool_execution_id
        JOIN runs asking ON asking.id=question.run_id
        LEFT JOIN channel_inbound_events asked ON asked.id=asking.channel_origin_event_id AND asked.owner_user_id=question.owner_user_id
        WHERE question.owner_user_id=@owner AND question.conversation_id=@conversation
        """;
    private const string HereSql = """
        COALESCE(asked.account_id=@account AND asked.native_scope_id IS NOT DISTINCT FROM @scope
            AND asked.native_conversation_id=@native_conversation AND asked.native_thread_id IS NOT DISTINCT FROM @thread, FALSE)
        """;
    private const string LatestSql = """
        NOT EXISTS (SELECT 1 FROM runs later WHERE later.conversation_id=question.conversation_id
            AND later.execution_scope_id=asking.execution_scope_id AND (later.created_at, later.id) > (asking.created_at, asking.id))
        """;

    private static void AddAddress(NpgsqlCommand command, ChannelInboundReceipt receipt, Guid conversationId)
    {
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("account", receipt.AccountId);
        ChannelInboxStore.AddNullableText(command, "scope", receipt.Address.ScopeId);
        command.Parameters.AddWithValue("native_conversation", receipt.Address.ConversationId);
        ChannelInboxStore.AddNullableText(command, "thread", receipt.Address.ThreadId);
    }

    private static async Task<IReadOnlyList<OpenCall>> ReadOpenAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt, Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT question.tool_execution_id, tool.provider_arguments_json, question.channel_answers::text, {HereSql}, {LatestSql}
            {OpenCallsSql} AND tool.provider_arguments_json IS NOT NULL
            ORDER BY question.created_at, question.tool_execution_id;
            """, connection, transaction);
        AddAddress(command, receipt, conversationId);
        var open = new List<OpenCall>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            if (AskUserTool.TryParseArguments(reader.GetString(1), out var arguments, out _)
                && JsonSerializer.Deserialize<Given[]>(reader.GetString(2), JsonSerializerOptions.Web) is { } answers
                && answers.Length < arguments!.Questions.Count)
                open.Add(new(reader.GetGuid(0), arguments, answers, reader.GetBoolean(3), reader.GetBoolean(4)));
        return open;
    }

    private static async Task<OpenCall?> RepliedToAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ChannelInboundReceipt receipt, IReadOnlyList<OpenCall> open, string nativeMessageId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT presentation->'question'->>'id', external_message_id FROM channel_outbox
            WHERE owner_user_id=@owner AND account_id=@account AND native_conversation_id=@native_conversation
              AND source_elicitation_id IS NULL AND elicitation_retired_at IS NULL AND presentation->>'kind'='question'
              AND external_message_id IS NOT NULL AND presentation->'question'->>'id'=ANY(@questions);
            """, connection, transaction);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        command.Parameters.AddWithValue("account", receipt.AccountId);
        command.Parameters.AddWithValue("native_conversation", receipt.Address.ConversationId);
        command.Parameters.AddWithValue("questions", open.Select(call => call.CurrentId.ToString("N")).ToArray());
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            if (ChannelAddressedTurns.SameNativeId(reader.GetString(1), nativeMessageId))
            {
                var id = reader.GetString(0);
                return open.First(call => call.CurrentId.ToString("N") == id);
            }
        return null;
    }

    /// <summary>
    /// Whether a card is what a message directly follows: that of the question of a call, or of a request for input or approval
    /// (<see cref="ChannelMcpElicitations"/>), by its id. The card was there before it, and nobody, the agent included, wrote
    /// anything at that address in between. Otherwise a "2" or "Yes" can be about something else: it was written before the
    /// question and waited for the run that asked it, or it answers another person, or the agent's later words. What cannot be
    /// known counts as something in between, because an answer can run a command: a card whose sending was not confirmed; a
    /// message of the agent that is being sent; words that came while the card was being sent; and a connection made after the
    /// card, whose missed messages may still be on their way. For a request a message is judged once, when it is first read: it
    /// waits as an ordinary one afterwards and must not approve a call because another request ended meanwhile, or by an edit.
    /// </summary>
    internal static async Task<bool> FollowsCardAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        ChannelInboundReceipt receipt, Guid asked, CancellationToken token)
    {
        static string SameAddress(string alias) => $"""
            {alias}.owner_user_id=current.owner_user_id AND {alias}.account_id=current.account_id
                AND {alias}.native_scope_id IS NOT DISTINCT FROM current.native_scope_id
                AND {alias}.native_conversation_id=current.native_conversation_id
                AND {alias}.native_thread_id IS NOT DISTINCT FROM current.native_thread_id
            """;
        // People can see a message from some moment between here and dispatched_at, when the channel confirmed it.
        static string SendingBegan(string alias) => $"""
            COALESCE((SELECT max(attempt.started_at) FROM channel_delivery_attempts attempt WHERE attempt.outbox_id={alias}.id), {alias}.dispatched_at)
            """;
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM channel_inbound_events current
                JOIN channel_outbox card ON {SameAddress("card")} AND card.presentation->>'kind'='question'
                    AND (card.source_elicitation_id=@asked
                        OR card.source_elicitation_id IS NULL AND card.presentation->'question'->>'id'=replace(@asked::text, '-', ''))
                    AND card.status='sent' AND card.dispatched_at < LEAST(current.created_at, current.occurred_at)
                WHERE current.id=@id AND current.owner_user_id=@owner
                  AND (card.source_elicitation_id IS NULL OR current.disposition IS NULL
                      OR current.disposition IN ('native_visibility_pending', 'storage_retry'))
                  AND NOT EXISTS (SELECT 1 FROM channel_account_runtime link WHERE link.account_id=current.account_id
                      AND link.connected_at > card.dispatched_at AND link.connected_at <= current.created_at)
                  AND NOT EXISTS (SELECT 1 FROM channel_outbox later WHERE {SameAddress("later")} AND later.id<>card.id
                      AND later.status IN ('sending', 'sent', 'indeterminate') AND later.updated_at >= card.dispatched_at
                      AND {SendingBegan("later")} >= card.dispatched_at AND {SendingBegan("later")} < current.created_at)
                  AND NOT EXISTS (SELECT 1 FROM channel_inbound_events said WHERE {SameAddress("said")} AND said.id<>current.id
                      AND said.kind IN ('message', 'command') AND said.created_at >= {SendingBegan("card")}
                      AND said.created_at <= current.created_at));
            """, connection, transaction);
        command.Parameters.AddWithValue("asked", asked);
        command.Parameters.AddWithValue("id", receipt.Id);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }

    private static Resolution Reply(string content, string status, string disposition, ChannelPresentationTone tone) =>
        new(Settled: new(ChannelMcpElicitations.AnswerOutcome.Reply, status, disposition, content, Notice(content, tone)));

    private static ChannelMessagePresentation Notice(string content, ChannelPresentationTone tone) =>
        new(ChannelPresentationKind.Notice, "Harness question", content, [new(ChannelPresentationSectionKind.Detail, "Details", content)], Tone: tone);

    // "2", "1, 3", "1 and 3", "#2" or "2.": numbers and nothing else.
    [GeneratedRegex(@"^#?\d{1,2}[.)]?(?:(?:\s*[,;+&]\s*|\s+(?:and\s+)?)#?\d{1,2}[.)]?)*$", RegexOptions.CultureInvariant)]
    private static partial Regex Numbers();

    [GeneratedRegex(@"\d+", RegexOptions.CultureInvariant)]
    private static partial Regex Digits();
}
