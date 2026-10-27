using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>
/// MCP requests for input in text channels (docs/channels.md#mcp-requests-for-input). A request
/// whose run came from a text channel message is presented where that message came from: a form
/// of exactly one enum (2-10 choices) or boolean field becomes a question (buttons, or a numbered
/// reply) with Decline and Cancel choices; any other request becomes a notice that it must be
/// answered in the Harness web UI, where the request card is. A URL request's link never enters
/// the channel. Replies to a presented question resolve the request through
/// <see cref="McpElicitationService.AnswerAsync"/> and are never admitted as turns or steering.
/// </summary>
internal static partial class ChannelMcpElicitations
{
    // Two choices of the contract's twelve are Decline and Cancel.
    internal const int MaxEnumChoices = ChannelPresentationContract.MaxQuestionChoices - 2;
    // Cloak cuts select labels at 100 characters and reports the selected label as the answer,
    // so a label kept within it identifies its choice exactly.
    internal const int MaxChoiceLabelCharacters = 100;
    // Within Cloak's 2,048-character card description, so the question keeps its controls.
    internal const int MaxQuestionTextCharacters = 2_000;
    internal const int MaxNoticeMessageCharacters = 1_500;
    internal const string WebLink = "[link shown in the Harness web UI]";

    /// <summary>One choice of a question: accept with the field's value, or decline / cancel.</summary>
    internal sealed record Choice(string Id, string Label, string? Description, string Action, JsonElement? Value);

    /// <summary>A question's choices with the field they answer.</summary>
    internal sealed record Question(McpElicitationField Field, IReadOnlyList<Choice> Choices);

    /// <summary>
    /// The question for a form of exactly one enum field with 2-10 choices or one boolean field, or
    /// null for every other request. Labels identify one choice each, typed or as Cloak's selection
    /// content; a form whose choices cannot be told apart that way is answered in the web UI.
    /// </summary>
    internal static Question? SimpleQuestion(string mode, IReadOnlyList<McpElicitationField>? fields)
    {
        if (mode != "form" || fields is not [var field]) return null;
        var choices = new List<Choice>(MaxEnumChoices + 2);
        if (field.Type == "boolean")
        {
            choices.Add(new("yes", "Yes", null, "accept", JsonSerializer.SerializeToElement(true)));
            choices.Add(new("no", "No", null, "accept", JsonSerializer.SerializeToElement(false)));
        }
        else if (field.Type == "enum" && field.Options is { Count: >= 2 and <= MaxEnumChoices } options)
        {
            for (var index = 0; index < options.Count; index++)
            {
                var label = TextBounds.Ellipsize(Whitespace().Replace(options[index].Title, " ").Trim(), MaxChoiceLabelCharacters);
                if (label.Length == 0) return null;
                choices.Add(new($"option-{index + 1}", label, null, "accept", JsonSerializer.SerializeToElement(options[index].Value)));
            }
        }
        else return null;
        choices.Add(new("decline", "Decline request", "Tell the server you will not answer", "decline", null));
        choices.Add(new("cancel", "Cancel request", "Dismiss the request without answering", "cancel", null));
        for (var first = 0; first < choices.Count; first++)
            for (var second = 0; second < choices.Count; second++)
                if (first != second && (string.Equals(choices[first].Label, choices[second].Label, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(choices[first].Label, choices[second].Id, StringComparison.OrdinalIgnoreCase)))
                    return null;
        return new(field, choices);
    }

    /// <summary>
    /// The choice a reply names. A typed reply is its number in the list or a label (ignoring
    /// case); a selected control's content is its label, or its id when Cloak could not recover
    /// the card's labels.
    /// </summary>
    internal static Choice? Match(Question question, string? content, bool selected)
    {
        var text = content?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (!selected && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number >= 1 && number <= question.Choices.Count ? question.Choices[number - 1] : null;
        return question.Choices.FirstOrDefault(choice => string.Equals(choice.Label, text, StringComparison.OrdinalIgnoreCase))
            ?? (selected ? question.Choices.FirstOrDefault(choice => choice.Id == text) : null);
    }

    /// <summary>The outbound message presenting a new request (canonical text and presentation).</summary>
    internal static ChannelOutboxStore.ChannelPresentationProjection Present(McpElicitationService.Created request)
    {
        var server = request.Context.ServerName;
        var title = $"Request from MCP server '{server}'";
        var deadline = request.ExpiresAt.ToUniversalTime().ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC";
        if (SimpleQuestion(request.Mode, request.Fields) is { } simple)
        {
            var field = simple.Field;
            var detail = (field.Title, field.Description) switch
            {
                ({ } fieldTitle, { } description) => $"{fieldTitle}: {description}",
                ({ } fieldTitle, null) => fieldTitle,
                (null, { } description) => description,
                _ => null
            };
            var context = detail is null ? "" : "\n\n" + TextBounds.Ellipsize(detail.Trim(), 500);
            string Prompt(string message) => $"MCP server '{server}' asks: {message}{context}";
            UserQuestion Ask(string prompt) => new(request.Id.ToString("D"), prompt,
                [.. simple.Choices.Select(choice => new UserQuestionChoice(choice.Id, choice.Label, choice.Description))]);
            var budget = MaxQuestionTextCharacters - ChannelPresentationContract.QuestionFallback(Ask(Prompt(""))).Length;
            var prompt = TextBounds.Ellipsize(Prompt(TextBounds.Ellipsize(request.Message, Math.Max(budget, 100))),
                ChannelPresentationContract.MaxQuestionPromptCharacters);
            var question = Ask(prompt);
            return new(
                $"{ChannelPresentationContract.QuestionFallback(question)}\n\nIf it is not answered by {deadline}, it is declined. You can also answer it in the Harness web UI.",
                new(ChannelPresentationKind.Question, title,
                    TextBounds.Ellipsize(prompt.Split('\n', 2)[0].Trim(), ChannelPresentationContract.MaxSummaryCharacters), [],
                    Tone: ChannelPresentationTone.Informational, Question: question,
                    Footer: $"Declined if not answered by {deadline}"));
        }

        string asks;
        var message = request.Message;
        if (request.Mode == "url")
        {
            // Never the link itself: a channel client could preview (fetch) it.
            message = AnyUrl().Replace(Redact(Redact(message, request.Url!), SchemeLess(request.Url!)), WebLink);
            asks = "It asks you to open a link. The link is shown only in the Harness web UI, where you can review it before opening it.";
        }
        else
        {
            var fields = request.Fields ?? [];
            var names = string.Join(", ", fields.Take(8).Select(field => field.Title ?? field.Name)) + (fields.Count > 8 ? ", …" : "");
            asks = fields.Count == 1
                ? $"It asks for {TextBounds.Ellipsize(names, 300)}, which can only be answered in the Harness web UI."
                : $"Its form has {fields.Count} fields ({TextBounds.Ellipsize(names, 300)}), so it can only be answered in the Harness web UI.";
        }
        var content = $"MCP server '{server}' asks: {TextBounds.Ellipsize(message, MaxNoticeMessageCharacters)}\n\n{asks} " +
            $"Open this conversation in the Harness web UI to answer it. If it is not answered by {deadline}, it is declined.";
        return new(content, new(ChannelPresentationKind.Notice, title,
            $"MCP server '{server}' needs an answer in the Harness web UI", [new(ChannelPresentationSectionKind.Detail, "Details", content)],
            Tone: ChannelPresentationTone.Warning, Footer: $"Declined if not answered by {deadline}"));

        static string Redact(string text, string value) => value.Length == 0 ? text : text.Replace(value, WebLink, StringComparison.OrdinalIgnoreCase);
        static string SchemeLess(string url) => url.IndexOf("://", StringComparison.Ordinal) is var at and >= 0 ? url[(at + 3)..] : url;
    }

    // The FIFO exemption of an inbound message (alias `current`): an answer to a request presented
    // here must not wait behind earlier messages, which can be waiting for the very run that asks.
    // A control names its request; a typed reply qualifies while a question is pending at its
    // address, and is requeued behind the earlier messages when it turns out not to be an answer.
    internal const string AnswerBypassesQueueSql = """
        current.channel_mode='text' AND (
            current.question_id IS NOT NULL AND EXISTS (
                SELECT 1 FROM channel_outbox asked
                WHERE asked.source_elicitation_id=current.question_id
                  AND asked.owner_user_id=current.owner_user_id)
            OR current.question_id IS NULL AND current.native_attachments='[]'::jsonb
               AND EXISTS (SELECT 1 FROM channel_outbox asked
        """ + PendingQuestionAtAddressSql + "))";

    // Requests presented as a question at the address of inbound event `current` and still
    // pending: the remainder of a query over channel_outbox `asked`.
    private const string PendingQuestionAtAddressSql = """

        INNER JOIN mcp_elicitations request
          ON request.id=asked.source_elicitation_id AND request.owner_user_id=asked.owner_user_id
        WHERE asked.source_elicitation_id IS NOT NULL
          AND asked.owner_user_id=current.owner_user_id AND asked.account_id=current.account_id
          AND asked.native_scope_id IS NOT DISTINCT FROM current.native_scope_id
          AND asked.native_conversation_id=current.native_conversation_id
          AND asked.native_thread_id IS NOT DISTINCT FROM current.native_thread_id
          AND asked.presentation->>'kind'='question'
          AND request.status='pending' AND request.expires_at > clock_timestamp()
        """;

    internal enum AnswerOutcome { NotAnAnswer, Requeue, Reply }

    /// <summary>What to do with an inbound message: nothing (not an answer), requeue it, or finish it with a reply.</summary>
    internal sealed record Answer(AnswerOutcome Outcome, string? Status = null, string? Disposition = null,
        string? Content = null, ChannelMessagePresentation? Presentation = null)
    {
        internal static readonly Answer None = new(AnswerOutcome.NotAnAnswer);
    }

    /// <summary>
    /// Resolves an inbound text message of an authorized route (its conversation) that answers a
    /// request presented in this channel: a control of the request's question, or a typed number
    /// or label while exactly one presented question is pending at the address. The answer is sent
    /// through <paramref name="service"/>; the reply confirms it or says the request is no longer
    /// pending. Anything else is not an answer and continues as an ordinary message.
    /// </summary>
    internal static async Task<Answer> ResolveAsync(string connectionString, McpElicitationService service,
        ChannelInboundReceipt receipt, Guid conversationId, CancellationToken token)
    {
        if (receipt.Kind != "message" || receipt.ChannelMode != "text"
            || receipt.QuestionId is null && (receipt.Attachments.Count > 0 || string.IsNullOrWhiteSpace(receipt.Content)))
            return Answer.None;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(token);
        McpElicitationService.View target;
        Question question;
        Choice? choice;
        if (receipt.QuestionId is { } questionId)
        {
            // Only a request's own question card carries its id; other ids are ask_user questions.
            await using (var presented = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM channel_outbox WHERE source_elicitation_id=@id AND owner_user_id=@owner)
                """, connection))
            {
                presented.Parameters.AddWithValue("id", questionId);
                presented.Parameters.AddWithValue("owner", receipt.OwnerUserId);
                if (!(bool)(await presented.ExecuteScalarAsync(token))!) return Answer.None;
            }
            var pending = await McpElicitationService.ListPendingAsync(connection, null, receipt.OwnerUserId, conversationId, token);
            if (pending.FirstOrDefault(view => view.Id == questionId) is not { } view
                || SimpleQuestion(view.Mode, Fields(view)) is not { } asked)
                return Stale();
            (target, question) = (view, asked);
            choice = Match(question, receipt.Content, selected: true);
        }
        else
        {
            var presentedIds = new HashSet<Guid>();
            var earlierWaiting = false;
            await using (var presented = new NpgsqlCommand($"""
                SELECT presented.id, {ChannelInboxStore.EarlierMessageWaitingSql}
                FROM channel_inbound_events current
                CROSS JOIN LATERAL (SELECT request.id FROM channel_outbox asked {PendingQuestionAtAddressSql}) presented
                WHERE current.id=@id AND current.owner_user_id=@owner;
                """, connection))
            {
                presented.Parameters.AddWithValue("id", receipt.Id);
                presented.Parameters.AddWithValue("owner", receipt.OwnerUserId);
                await using var reader = await presented.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    presentedIds.Add(reader.GetGuid(0));
                    earlierWaiting = reader.GetBoolean(1);
                }
            }
            if (presentedIds.Count == 0) return Answer.None;
            var pending = await McpElicitationService.ListPendingAsync(connection, null, receipt.OwnerUserId, conversationId, token);
            var questions = pending.Where(view => presentedIds.Contains(view.Id))
                .Select(view => (View: view, Question: SimpleQuestion(view.Mode, Fields(view))))
                .Where(candidate => candidate.Question is not null).ToArray();
            choice = questions is [var only] ? Match(only.Question!, receipt.Content, selected: false) : null;
            // Not an answer: it keeps its place behind the earlier messages of its address.
            if (choice is null) return earlierWaiting ? new(AnswerOutcome.Requeue) : Answer.None;
            (target, question) = (questions[0].View, questions[0].Question!);
        }

        var server = target.ServerName;
        if (choice is null)
            return Reply("failed", "invalid_mcp_elicitation_answer",
                $"Harness could not match that answer to the choices of MCP server '{server}'. Answer the request in the Harness web UI.",
                ChannelPresentationTone.Error, "MCP request for input");
        string status;
        try
        {
            status = await service.AnswerAsync(receipt.OwnerUserId, conversationId, target.Id, choice.Action,
                choice.Value is { } value ? JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [question.Field.Name] = value }) : null,
                token);
        }
        catch (McpException exception) when (exception.Code is "elicitation_not_found" or "elicitation_closed")
        {
            return Stale();
        }
        catch (McpException exception)
        {
            return Reply("failed", "invalid_mcp_elicitation_answer",
                $"Harness could not send that answer to MCP server '{server}': {TextBounds.BoundDiagnostic(exception.Message, 500)}",
                ChannelPresentationTone.Error, $"Request from MCP server '{server}'");
        }
        return status switch
        {
            "accepted" => Reply("admitted", "mcp_elicitation_answered", $"Sent “{choice.Label}” to MCP server '{server}'.",
                ChannelPresentationTone.Success, $"Request from MCP server '{server}'"),
            "declined" => Reply("admitted", "mcp_elicitation_answered", $"Declined the request from MCP server '{server}'.",
                ChannelPresentationTone.Informational, $"Request from MCP server '{server}'"),
            _ => Reply("admitted", "mcp_elicitation_answered", $"Cancelled the request from MCP server '{server}'.",
                ChannelPresentationTone.Informational, $"Request from MCP server '{server}'")
        };

        static IReadOnlyList<McpElicitationField>? Fields(McpElicitationService.View view) =>
            view.Fields is { } fields ? McpElicitationForm.FromJson(fields) : null;
        static Answer Stale() => Reply("ignored", "stale_mcp_elicitation",
            "That MCP request for input is no longer pending. Please use the current conversation instead.",
            ChannelPresentationTone.Warning, "MCP request for input");
        static Answer Reply(string status, string disposition, string content, ChannelPresentationTone tone, string title) =>
            new(AnswerOutcome.Reply, status, disposition, content, new(ChannelPresentationKind.Notice, title, content,
                [new(ChannelPresentationSectionKind.Detail, "Details", content)], Tone: tone));
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\b[A-Za-z][A-Za-z0-9+.\-]*://\S+", RegexOptions.CultureInvariant)]
    private static partial Regex AnyUrl();
}

/// <summary>
/// Presents each new MCP request for input in the text channel its run's turn came from (the
/// run's channel origin, as its replies are), as one outbound message keyed by the request.
/// Runs started elsewhere (Web, schedules) and voice turns enqueue nothing: the web card stays.
/// </summary>
internal sealed class ChannelMcpElicitationPresenter(IConfiguration configuration, ChannelTransportWakeSignal outboxWakeSignal)
    : IMcpElicitationObserver
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    public async Task CreatedAsync(McpElicitationService.Created request, CancellationToken token)
    {
        var projection = ChannelMcpElicitations.Present(request);
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(token);
        await using var command = new NpgsqlCommand("""
            INSERT INTO channel_outbox (
                id, owner_user_id, account_id, source_event_id, source_elicitation_id, conversation_kind,
                native_scope_id, native_conversation_id, native_thread_id,
                native_target_user_id, native_group_id, content, presentation, presentation_pending)
            SELECT gen_random_uuid(), e.owner_user_id, e.account_id, e.id, @elicitation, e.conversation_kind,
                   e.native_scope_id, e.native_conversation_id, e.native_thread_id,
                   CASE WHEN e.conversation_kind='direct' THEN e.native_user_id ELSE NULL END,
                   e.native_group_id, @content, @presentation, FALSE
            FROM runs r
            INNER JOIN channel_inbound_events e
              ON e.id=r.channel_origin_event_id AND e.owner_user_id=r.owner_user_id
            WHERE r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=@conversation
              AND e.status='admitted' AND e.kind='message' AND e.channel_mode='text'
            ON CONFLICT DO NOTHING;
            """, connection);
        command.Parameters.AddWithValue("elicitation", request.Id);
        command.Parameters.AddWithValue("run", request.Context.RunId);
        command.Parameters.AddWithValue("owner", request.Context.OwnerUserId);
        command.Parameters.AddWithValue("conversation", request.Context.ConversationId);
        command.Parameters.AddWithValue("content", projection.Content);
        command.Parameters.Add("presentation", NpgsqlDbType.Jsonb).Value = ChannelOutboxStore.SerializePresentation(projection.Presentation!);
        if (await command.ExecuteNonQueryAsync(token) == 1) outboxWakeSignal.Signal();
    }
}
