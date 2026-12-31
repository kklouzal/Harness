using System.Collections.Concurrent;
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
    /// case), and neither when it is the label of one choice and the number of another ("1" of 0, 1, 2);
    /// a selected control's content is its label, or its id when Cloak could not recover
    /// the card's labels.
    /// </summary>
    internal static Choice? Match(Question question, string? content, bool selected)
    {
        var text = content?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        var labelled = question.Choices.FirstOrDefault(choice => string.Equals(choice.Label, text, StringComparison.OrdinalIgnoreCase));
        if (selected) return labelled ?? question.Choices.FirstOrDefault(choice => choice.Id == text);
        var numbered = int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1
            && number <= question.Choices.Count ? question.Choices[number - 1] : null;
        return labelled is null || numbered is null || labelled == numbered ? labelled ?? numbered : null;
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
            var budget = MaxQuestionTextCharacters - ChannelPresentationContract.QuestionFallback(Ask(Prompt("")), channelMessage: true).Length;
            var prompt = TextBounds.Ellipsize(Prompt(TextBounds.Ellipsize(request.Message, Math.Max(budget, 100))),
                ChannelPresentationContract.MaxQuestionPromptCharacters);
            var question = Ask(prompt);
            return new(
                $"{ChannelPresentationContract.QuestionFallback(question, channelMessage: true)}\n\nIf it is not answered by {deadline}, it is declined. You can also answer it in the Harness web UI.",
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
    // here (an MCP request for input or a device confirmation, ChannelDeviceConfirmations) must not
    // wait behind earlier messages, which can be waiting for the very run that asks.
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

    // Requests (MCP requests for input and device confirmations) presented as a question at the address of inbound event
    // `current` and still pending: the remainder of a query over channel_outbox `asked`.
    private const string PendingQuestionAtAddressSql = """

        INNER JOIN (SELECT id, owner_user_id, status, expires_at FROM mcp_elicitations
                    UNION ALL SELECT id, owner_user_id, status, expires_at FROM device_action_confirmations) request
          ON request.id=asked.source_elicitation_id AND request.owner_user_id=asked.owner_user_id
        WHERE asked.source_elicitation_id IS NOT NULL
          AND asked.owner_user_id=current.owner_user_id AND asked.account_id=current.account_id
          AND asked.native_scope_id IS NOT DISTINCT FROM current.native_scope_id
          AND asked.native_conversation_id=current.native_conversation_id
          AND asked.native_thread_id IS NOT DISTINCT FROM current.native_thread_id
          AND asked.presentation->>'kind'='question'
          AND request.status='pending' AND request.expires_at > clock_timestamp()
        """;

    /// <summary>Whether a request presented where an inbound message came from still waits for its answer.</summary>
    internal static async Task<bool> PendingHereAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, ChannelInboundReceipt receipt,
        CancellationToken token)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM channel_inbound_events current
                CROSS JOIN LATERAL (SELECT 1 FROM channel_outbox asked {PendingQuestionAtAddressSql}) presented
                WHERE current.id=@id AND current.owner_user_id=@owner);
            """, connection, transaction);
        command.Parameters.AddWithValue("id", receipt.Id);
        command.Parameters.AddWithValue("owner", receipt.OwnerUserId);
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }

    internal enum AnswerOutcome { NotAnAnswer, Requeue, Reply, Finished }

    /// <summary>
    /// What to do with an inbound message: nothing (not an answer), requeue it, finish it with a
    /// reply, or nothing more because the answer already finished it (<see cref="Finished"/> is
    /// the inbox's finish result, for its wake-ups).
    /// </summary>
    internal sealed record Answer(AnswerOutcome Outcome, string? Status = null, string? Disposition = null,
        string? Content = null, ChannelMessagePresentation? Presentation = null, bool? Finished = null)
    {
        internal static readonly Answer None = new(AnswerOutcome.NotAnAnswer);
    }

    /// <summary>
    /// Resolves an inbound text message of an authorized route (its conversation) that answers a
    /// request presented in this channel: a control of the request's question, a typed number or label in a reply to the
    /// request's message, or one as the next message after it while exactly one question is pending at the address. A device
    /// confirmation is answered by <see cref="ChannelDeviceConfirmations.AnswerAsync"/>. An MCP
    /// answer is sent through <paramref name="service"/> in one transaction with the event's
    /// finish and its confirming reply (<see cref="AnswerOutcome.Finished"/>), after
    /// <paramref name="discardAttachments"/>; a reply says the request is no longer pending.
    /// Anything else is not an answer and continues as an ordinary message.
    /// </summary>
    internal static async Task<Answer> ResolveAsync(string connectionString, McpElicitationService? service, DeviceConfirmationService? devices,
        ChannelInboundReceipt receipt, Guid conversationId, Func<Task> discardAttachments, CancellationToken token)
    {
        if (receipt.Kind != "message" || receipt.ChannelMode != "text"
            || receipt.QuestionId is null && (receipt.Attachments.Count > 0 || string.IsNullOrWhiteSpace(receipt.Content)))
            return Answer.None;
        // The reads close before the files are discarded and the answer is sent.
        McpElicitationService.View? target = null;
        Question? question = null;
        Choice? choice = null;
        DeviceConfirmationService.View? device = null;
        ChannelDeviceConfirmations.Choice? deviceChoice = null;
        await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, receipt.OwnerUserId, token))
        {
            var connection = ownerDb.Connection;
            if (receipt.QuestionId is { } questionId)
            {
                // Only a request's own question card carries its id; other ids are ask_user questions. A multi-user channel's
                // notice carries it too but has no controls, so a control naming it is not an answer.
                await using (var presented = new NpgsqlCommand("""
                    SELECT EXISTS (SELECT 1 FROM channel_outbox WHERE source_elicitation_id=@id AND owner_user_id=@owner
                        AND presentation->>'kind'='question')
                    """, connection))
                {
                    presented.Parameters.AddWithValue("id", questionId);
                    presented.Parameters.AddWithValue("owner", receipt.OwnerUserId);
                    if (!(bool)(await presented.ExecuteScalarAsync(token))!) return Answer.None;
                }
                if (devices is not null)
                {
                    var pendingDevices = await DeviceConfirmationService.ListPendingAsync(connection, ownerDb.Transaction, receipt.OwnerUserId,
                        conversationId, token);
                    device = pendingDevices.FirstOrDefault(view => view.Id == questionId);
                    if (device is not null)
                        deviceChoice = ChannelDeviceConfirmations.Match(ChannelDeviceConfirmations.Choices(device.Findings, device.OnceOnly),
                            receipt.Content, selected: true);
                    else if (await ChannelDeviceConfirmations.ExistsAsync(connection, receipt.OwnerUserId, questionId, token))
                        return ChannelDeviceConfirmations.Stale();
                }
                if (device is null)
                {
                    if (service is null) return Stale();
                    var pending = await McpElicitationService.ListPendingAsync(connection, ownerDb.Transaction, receipt.OwnerUserId, conversationId, token);
                    if (pending.FirstOrDefault(view => view.Id == questionId) is not { } view
                        || SimpleQuestion(view.Mode, Fields(view)) is not { } asked)
                        return Stale();
                    (target, question) = (view, asked);
                    choice = Match(question, receipt.Content, selected: true);
                }
            }
            else
            {
                var presentedIds = new HashSet<Guid>();
                Guid? named = null;
                var earlierWaiting = false;
                await using (var presented = new NpgsqlCommand($"""
                    SELECT presented.id, {ChannelInboxStore.EarlierMessageWaitingSql}, presented.external_message_id
                    FROM channel_inbound_events current
                    CROSS JOIN LATERAL (SELECT request.id, asked.external_message_id FROM channel_outbox asked {PendingQuestionAtAddressSql}) presented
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
                        if (receipt.RepliedTo is { } reply && !reader.IsDBNull(2)
                            && ChannelAddressedTurns.SameNativeId(reader.GetString(2), reply.NativeMessageId)) named = reader.GetGuid(0);
                    }
                }
                if (presentedIds.Count == 0) return Answer.None;
                // A reply to a request's message names it. Otherwise nothing here is an answer while a question of the agent
                // (ask_user) is open at the address too: a "1" meant for that one must not approve a call.
                // A reply to any other message is about that one.
                if (named is { } request) presentedIds.IntersectWith([request]);
                else if (receipt.RepliedTo is not null || presentedIds.Count > 1
                         || await ChannelQuestions.OpenHereAsync(connection, ownerDb.Transaction, receipt, conversationId, token)) presentedIds.Clear();
                var questions = service is null ? []
                    : (await McpElicitationService.ListPendingAsync(connection, ownerDb.Transaction, receipt.OwnerUserId, conversationId, token))
                        .Where(view => presentedIds.Contains(view.Id))
                        .Select(view => (View: view, Question: SimpleQuestion(view.Mode, Fields(view))))
                        .Where(candidate => candidate.Question is not null).ToArray();
                var confirmations = devices is null ? []
                    : (await DeviceConfirmationService.ListPendingAsync(connection, ownerDb.Transaction, receipt.OwnerUserId, conversationId, token))
                        .Where(view => presentedIds.Contains(view.Id)).ToArray();
                // A typed reply answers only the one question pending at its address.
                if (questions.Length + confirmations.Length == 1)
                {
                    if (confirmations is [var only])
                    {
                        device = only;
                        deviceChoice = ChannelDeviceConfirmations.Match(ChannelDeviceConfirmations.Choices(only.Findings, only.OnceOnly),
                            receipt.Content, selected: false);
                    }
                    else
                    {
                        (target, question) = (questions[0].View, questions[0].Question!);
                        choice = Match(question, receipt.Content, selected: false);
                    }
                }
                // Without a control or a reply only the very next message is unmistakable: a "yes" to somebody else, or to the
                // agent's later words, must not approve a call.
                if ((choice is not null || deviceChoice is not null) && named is null
                    && !await ChannelQuestions.FollowsCardAsync(connection, ownerDb.Transaction, receipt, device?.Id ?? target!.Id, token))
                    (choice, deviceChoice) = (null, null);
                // Not an answer: it keeps its place behind the earlier messages of its address.
                if (choice is null && deviceChoice is null) return earlierWaiting ? new(AnswerOutcome.Requeue) : Answer.None;
            }
        }

        if (device is not null)
            return await ChannelDeviceConfirmations.AnswerAsync(devices!, receipt, conversationId, device, deviceChoice, discardAttachments, token);
        var server = target!.ServerName;
        if (choice is null)
            return Reply("failed", "invalid_mcp_elicitation_answer",
                $"Harness could not match that answer to the choices of MCP server '{server}'. Answer the request in the Harness web UI.",
                ChannelPresentationTone.Error, "MCP request for input");
        bool? finished = null;
        try
        {
            await discardAttachments();
            // The confirmation commits with the answer, so a crash or failure leaves both or neither:
            // a retried event either answers again or finds the request answered by itself.
            await service!.AnswerAsync(receipt.OwnerUserId, conversationId, target.Id, choice.Action,
                choice.Value is { } value ? JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [question!.Field.Name] = value }) : null,
                async (connection, transaction, status, recordToken) =>
                {
                    var reply = Confirmation(status, choice.Label, server);
                    finished = await ChannelInboxStore.FinishWithResponseAsync(connection, transaction, receipt, reply.Status!,
                        reply.Disposition!, reply.Content!, reply.Presentation, recordToken);
                    return finished is true;
                },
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
        return new(AnswerOutcome.Finished, Finished: finished);

        static Answer Confirmation(string status, string label, string server) => status switch
        {
            "accepted" => Reply("admitted", "mcp_elicitation_answered", $"Sent “{label}” to MCP server '{server}'.",
                ChannelPresentationTone.Success, $"Request from MCP server '{server}'"),
            "declined" => Reply("admitted", "mcp_elicitation_answered", $"Declined the request from MCP server '{server}'.",
                ChannelPresentationTone.Informational, $"Request from MCP server '{server}'"),
            _ => Reply("admitted", "mcp_elicitation_answered", $"Cancelled the request from MCP server '{server}'.",
                ChannelPresentationTone.Informational, $"Request from MCP server '{server}'")
        };
        static IReadOnlyList<McpElicitationField>? Fields(McpElicitationService.View view) =>
            view.Fields is { } fields ? McpElicitationForm.FromJson(fields) : null;
        static Answer Stale() => Reply("ignored", "stale_mcp_elicitation",
            "That MCP request for input is no longer pending: it was already answered, or it expired or was cancelled.",
            ChannelPresentationTone.Warning, "MCP request for input");
    }

    /// <summary>A reply that finishes an inbound message: a notice with its text as the detail.</summary>
    internal static Answer Reply(string status, string disposition, string content, ChannelPresentationTone tone, string title) =>
        new(AnswerOutcome.Reply, status, disposition, content, new(ChannelPresentationKind.Notice,
            TextBounds.Ellipsize(title, ChannelPresentationContract.MaxTitleCharacters), content,
            [new(ChannelPresentationSectionKind.Detail, "Details", content)], Tone: tone));

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\b[A-Za-z][A-Za-z0-9+.\-]*://\S+", RegexOptions.CultureInvariant)]
    private static partial Regex AnyUrl();
}

/// <summary>
/// Presents each new MCP request for input, and each device confirmation (<see cref="ChannelDeviceConfirmations"/>), in the
/// text channel its run's turn came from (the run's channel origin, as its replies are), as one outbound message keyed by the
/// request. Runs started elsewhere (Web, schedules) and voice turns enqueue nothing: the web card stays.
/// A request that is no longer pending wakes <see cref="ChannelMcpElicitationCardWorker"/>,
/// which retires its question card.
/// </summary>
internal sealed class ChannelMcpElicitationPresenter(IConfiguration configuration, ChannelTransportWakeSignal outboxWakeSignal,
    ChannelMcpElicitationCardWakeSignal cardWakeSignal)
    : IMcpElicitationObserver, IDeviceConfirmationObserver
{
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    public Task CreatedAsync(McpElicitationService.Created request, CancellationToken token)
    {
        var projection = ChannelMcpElicitations.Present(request);
        return PresentAsync(request.Id, request.Context.OwnerUserId, request.Context.RunId, request.Context.ConversationId, projection, projection, token);
    }

    // A multi-user channel gets the notice: the people there are not all the owner, who alone may confirm. A subagent's is
    // presented where the turn it works for came from.
    public Task CreatedAsync(DeviceConfirmationService.Created request, CancellationToken token)
    {
        var (question, notice) = ChannelDeviceConfirmations.Present(request);
        return PresentAsync(request.Id, request.Context.OwnerUserId, request.AskedAt.Run, request.AskedAt.Conversation, question, notice, token);
    }

    private async Task PresentAsync(Guid id, Guid owner, Guid run, Guid conversation, ChannelOutboxStore.ChannelPresentationProjection projection,
        ChannelOutboxStore.ChannelPresentationProjection multiUser, CancellationToken token)
    {
        int inserted;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token))
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO channel_outbox (
                    id, owner_user_id, account_id, source_event_id, source_elicitation_id, conversation_kind,
                    native_scope_id, native_conversation_id, native_thread_id,
                    native_target_user_id, native_group_id, content, presentation, presentation_pending)
                SELECT gen_random_uuid(), e.owner_user_id, e.account_id, e.id, @elicitation, e.conversation_kind,
                       e.native_scope_id, e.native_conversation_id, e.native_thread_id,
                       CASE WHEN e.conversation_kind='direct' THEN e.native_user_id ELSE NULL END,
                       e.native_group_id,
                       CASE WHEN r.multi_user_channel THEN @multi_content ELSE @content END,
                       CASE WHEN r.multi_user_channel THEN @multi_presentation ELSE @presentation END, FALSE
                FROM runs r
                INNER JOIN channel_inbound_events e
                  ON e.id=r.channel_origin_event_id AND e.owner_user_id=r.owner_user_id
                WHERE r.id=@run AND r.owner_user_id=@owner AND r.conversation_id=@conversation
                  AND e.status='admitted' AND e.kind='message' AND e.channel_mode='text'
                ON CONFLICT DO NOTHING;
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("elicitation", id);
            command.Parameters.AddWithValue("run", run);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("conversation", conversation);
            command.Parameters.AddWithValue("content", projection.Content);
            command.Parameters.Add("presentation", NpgsqlDbType.Jsonb).Value = ChannelOutboxStore.SerializePresentation(projection.Presentation!);
            command.Parameters.AddWithValue("multi_content", multiUser.Content);
            command.Parameters.Add("multi_presentation", NpgsqlDbType.Jsonb).Value = ChannelOutboxStore.SerializePresentation(multiUser.Presentation!);
            inserted = await command.ExecuteNonQueryAsync(token);
        }
        if (inserted == 1) outboxWakeSignal.Signal();
    }

    public Task ResolvedAsync(McpElicitationService.Resolved request, CancellationToken token)
    {
        cardWakeSignal.Signal();
        return Task.CompletedTask;
    }

    public Task ResolvedAsync(DeviceConfirmationService.Resolved request, CancellationToken token)
    {
        cardWakeSignal.Signal();
        return Task.CompletedTask;
    }
}

/// <summary>
/// Wakes <see cref="ChannelMcpElicitationCardWorker"/>. <see cref="AccountConnected"/> also ends the wait of the cards
/// that found that account not connected, so their retirement follows the reconnection instead of their wait.
/// </summary>
internal sealed class ChannelMcpElicitationCardWakeSignal : CoalescingWakeSignal
{
    // At most one entry per channel account, taken by the worker's next pass.
    private readonly ConcurrentDictionary<Guid, byte> _connected = new();

    internal void AccountConnected(Guid accountId)
    {
        _connected.TryAdd(accountId, 0);
        Signal();
    }

    internal IReadOnlySet<Guid> TakeConnectedAccounts()
    {
        if (_connected.IsEmpty) return EmptyAccounts;
        var taken = new HashSet<Guid>();
        foreach (var account in _connected.Keys)
            if (_connected.TryRemove(account, out _)) taken.Add(account);
        return taken;
    }

    private static readonly IReadOnlySet<Guid> EmptyAccounts = new HashSet<Guid>();
}

/// <summary>
/// Retires the question card of each presented MCP request or device confirmation that is no longer pending (answered
/// here or in the web UI, declined, cancelled, expired, or closed at startup), and of each ask_user question that is no
/// longer the one its call waits for (<see cref="ChannelQuestions"/>): the channel's
/// <see cref="IChannelQuestionRetirementCapability"/> removes its controls and shows the outcome,
/// as Cloak does by itself when a control is used. Driven by the durable rows, so it is idempotent
/// and resumes after a restart; resolutions wake it and it also polls (a request can expire with
/// nobody closing its row, and a card can be sent after its request was resolved). A card is
/// settled once retired, when it can never be retired, or after <see cref="MaxAttempts"/> failures;
/// retirement is presentation only and never changes the request or the reply.
/// </summary>
internal sealed class ChannelMcpElicitationCardWorker(
    IConfiguration configuration,
    ChannelAdapterCatalog adapters,
    ChannelMcpElicitationCardWakeSignal wakeSignal,
    DatabaseInitializationReadiness readiness,
    TimeProvider timeProvider,
    ILogger<ChannelMcpElicitationCardWorker> logger) : BackgroundService
{
    internal const int MaxAttempts = 8;
    private const int BatchSize = 64;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);
    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
    // Each card's next attempt: a TimeProvider.GetTimestamp() reading and the backoff after it, an
    // elapsed interval that a wall-clock step cannot stall, and the account it waits to connect, if that is why it waits.
    private readonly Dictionary<Guid, (long FailedAt, TimeSpan Delay, Guid? Disconnected)> _retryAt = [];
    private readonly OwnerRotation _rotation = new();

    private sealed record Card(Guid Id, Guid OwnerUserId, ChannelAccountContext Account, ChannelQuestionRetirement? Retirement);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await readiness.WaitAsync(stoppingToken);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await ReconcileOnceAsync(stoppingToken); }
                catch (Exception exception) when (exception is NpgsqlException or TimeoutException)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(exception, "Question card retirement storage failed; retrying");
                }
                await wakeSignal.WaitAsync(RefreshInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task ReconcileOnceAsync(CancellationToken token)
    {
        // A card that waited for its account to connect is retried as soon as it has. Taken before any card is tried, so a
        // reconnection after this point is seen by the next pass, which its signal starts.
        var connected = wakeSignal.TakeConnectedAccounts();
        if (connected.Count > 0)
            foreach (var (id, retry) in _retryAt.ToArray())
                if (retry.Disconnected is { } account && connected.Contains(account)) _retryAt.Remove(id);
        // Cards waiting for their retry are left out of the batch, so they never crowd out newer cards.
        bool Waiting((long FailedAt, TimeSpan Delay, Guid? Disconnected) retry) => timeProvider.GetElapsedTime(retry.FailedAt) < retry.Delay;
        var waiting = _retryAt.Where(entry => Waiting(entry.Value)).Select(entry => entry.Key).ToHashSet();
        var cards = await ReadAsync(waiting.ToArray(), token);
        var current = cards.Select(card => card.Id).ToHashSet();
        foreach (var stale in _retryAt.Keys.Where(id => !waiting.Contains(id) && !current.Contains(id)).ToArray())
            _retryAt.Remove(stale);
        foreach (var card in cards)
        {
            if (card.Retirement is null)
            {
                await SettleAsync(card, "The channel reported no message id for the card.", token);
                continue;
            }
            // A channel without question retirement keeps the card as posted; its controls are revalidated.
            if (!adapters.TryResolveCapability<IChannelQuestionRetirementCapability>(card.Account.Type, out var capability) || capability is null)
            {
                await SettleAsync(card, null, token);
                continue;
            }
            try
            {
                await capability.RetireQuestionAsync(card.Account, card.Retirement, token);
                _retryAt.Remove(card.Id);
                await SettleAsync(card, null, token);
            }
            catch (ChannelQuestionRetirementNotRecoverableException exception)
            {
                _retryAt.Remove(card.Id);
                await SettleAsync(card, exception.Message, token);
            }
            catch (ChannelAuthenticationUnavailableException)
            {
                // The account is not connected: not an attempt; retried once it is (AccountConnected), or after a minute.
                _retryAt[card.Id] = (timeProvider.GetTimestamp(), TimeSpan.FromSeconds(60), card.Account.Id);
            }
            catch (Exception exception) when (!token.IsCancellationRequested && exception is not (NpgsqlException or TimeoutException))
            {
                var attempts = await FailAsync(card, exception.Message, token);
                _retryAt[card.Id] = (timeProvider.GetTimestamp(), TimeSpan.FromSeconds(Math.Min(300, 5 << Math.Min(attempts - 1, 6))), null);
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Retiring the question card of outbox message {OutboxId} failed (attempt {Attempt} of {MaxAttempts}, {ErrorType})",
                        card.Id, attempts, MaxAttempts, exception.GetType().Name);
            }
        }
    }

    /// <summary>What the retired card says about its request.</summary>
    internal static string Outcome(string? status, string? resolution, bool deviceConfirmation = false)
    {
        var detail = resolution is null or "Answered by the owner." ? null : TextBounds.Ellipsize(resolution, 200);
        var label = status switch
        {
            "accepted" => "Request answered",
            "approved_once" => "Approved once",
            "approved_conversation" => "Approved for this conversation",
            "approved_folder" => "Approved, and the folder added",
            // A confirmation's control reads Deny, and its reply "Denied": the retired card says the same.
            "declined" => deviceConfirmation ? "Denied" : "Request declined",
            "cancelled" => "Request cancelled",
            "expired" or "pending" => deviceConfirmation ? "Declined" : "Request expired",
            _ => "Request closed"
        };
        return detail is null ? label : $"{label}: {detail}";
    }

    private async Task<IReadOnlyList<Card>> ReadAsync(Guid[] waiting, CancellationToken token)
    {
        // The cards of ask_user questions: normally only the ones still open are unretired, so the index holds few.
        const string askedSql = """
            SELECT o.id, a.id, a.state_namespace, a.type, a.configuration::text,
                   o.conversation_kind, o.native_scope_id, o.native_conversation_id, o.native_thread_id,
                   o.native_target_user_id, o.native_group_id, o.external_message_id, o.presentation->'question'->>'id', o.dispatched_at
            FROM channel_outbox o
            INNER JOIN channel_accounts a ON a.id=o.account_id
            WHERE o.owner_user_id=@owner
              AND o.source_elicitation_id IS NULL AND o.elicitation_retired_at IS NULL AND o.status='sent'
              AND o.presentation->>'kind'='question'
              AND a.enabled AND a.authentication_state IN ('not_required','authenticated')
              AND NOT (o.id = ANY(@waiting))
            ORDER BY o.created_at, o.id;
            """;
        // A pending request past its expiry can no longer be answered (an answer requires
        // expires_at in the future), so its card is retired as expired. The card names an MCP
        // request or a device confirmation; neither row means it is gone.
        const string sql = """
            SELECT o.id, a.id, a.state_namespace, a.type, a.configuration::text,
                   o.conversation_kind, o.native_scope_id, o.native_conversation_id, o.native_thread_id,
                   o.native_target_user_id, o.native_group_id, o.external_message_id, o.source_elicitation_id,
                   COALESCE(e.status, d.status, 'closed'), COALESCE(e.resolution, d.resolution), o.dispatched_at,
                   d.id IS NOT NULL
            FROM channel_outbox o
            INNER JOIN channel_accounts a ON a.id=o.account_id
            LEFT JOIN mcp_elicitations e ON e.id=o.source_elicitation_id AND e.owner_user_id=o.owner_user_id
            LEFT JOIN device_action_confirmations d ON d.id=o.source_elicitation_id AND d.owner_user_id=o.owner_user_id
            WHERE o.owner_user_id=@owner
              AND o.source_elicitation_id IS NOT NULL AND o.elicitation_retired_at IS NULL AND o.status='sent'
              AND o.presentation->>'kind'='question'
              AND COALESCE(e.status <> 'pending' OR e.expires_at <= clock_timestamp(),
                           d.status <> 'pending' OR d.expires_at <= clock_timestamp(), TRUE)
              AND a.enabled AND a.authentication_state IN ('not_required','authenticated')
              AND NOT (o.id = ANY(@waiting))
            ORDER BY o.created_at, o.id
            LIMIT @limit;
            """;
        var cards = new List<Card>();
        foreach (var owner in await _rotation.ScanAsync(_connectionString, token))
        {
            await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
            await using var command = new NpgsqlCommand(sql, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("limit", BatchSize);
            command.Parameters.AddWithValue("waiting", waiting);
            await using (var reader = await command.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token))
                    cards.Add(ReadCard(reader, owner, reader.GetGuid(12).ToString("D"), 15,
                        Outcome(reader.GetString(13), reader.IsDBNull(14) ? null : reader.GetString(14), reader.GetBoolean(16))));
            var asked = new List<Card>();
            await using (var read = new NpgsqlCommand(askedSql, ownerDb.Connection))
            {
                read.Parameters.AddWithValue("owner", owner);
                read.Parameters.AddWithValue("waiting", waiting);
                await using var reader = await read.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                    asked.Add(ReadCard(reader, owner, reader.GetString(12), 13, ChannelQuestions.Closed));
            }
            if (asked.Count == 0) continue;
            // Read after the cards: a question that is open when its card is read and closes meanwhile may go either way.
            var open = await ChannelQuestions.OpenQuestionIdsAsync(ownerDb.Connection, owner, token);
            cards.AddRange(asked.Where(card => card.Retirement is null || !open.Contains(card.Retirement.QuestionId)).Take(BatchSize));
        }
        return cards;
    }

    private static Card ReadCard(NpgsqlDataReader reader, Guid owner, string questionId, int sentAt, string outcome)
    {
        string? Text(int ordinal) => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        var account = new ChannelAccountContext(reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3), ChannelConfiguration.Parse(reader.GetString(4)));
        return new(reader.GetGuid(0), owner, account, Text(11) is { } messageId
            ? new(reader.GetString(5), new(Text(6), reader.GetString(7), Text(8)), Text(9), Text(10), messageId,
                reader.IsDBNull(sentAt) ? null : reader.GetDateTime(sentAt), questionId, outcome)
            : null);
    }

    private async Task SettleAsync(Card card, string? error, CancellationToken token)
    {
        var owner = card.OwnerUserId;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            UPDATE channel_outbox
            SET elicitation_retired_at=clock_timestamp(), elicitation_retirement_error=@error, updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND elicitation_retired_at IS NULL;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", card.Id);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.Add("error", NpgsqlDbType.Text).Value = error is null ? DBNull.Value : TextBounds.BoundDiagnostic(error, 1_000);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<int> FailAsync(Card card, string error, CancellationToken token)
    {
        var owner = card.OwnerUserId;
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, owner, token);
        await using var command = new NpgsqlCommand("""
            UPDATE channel_outbox
            SET elicitation_retirement_attempts=elicitation_retirement_attempts + 1,
                elicitation_retirement_error=@error,
                elicitation_retired_at=CASE WHEN elicitation_retirement_attempts + 1 >= @max THEN clock_timestamp() END,
                updated_at=clock_timestamp()
            WHERE id=@id AND owner_user_id=@owner AND elicitation_retired_at IS NULL
            RETURNING elicitation_retirement_attempts;
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("id", card.Id);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("error", TextBounds.BoundDiagnostic(error, 1_000));
        command.Parameters.AddWithValue("max", MaxAttempts);
        return await command.ExecuteScalarAsync(token) is int attempts ? attempts : MaxAttempts;
    }
}
