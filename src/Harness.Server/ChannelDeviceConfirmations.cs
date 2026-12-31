using System.Globalization;
using Npgsql;

/// <summary>
/// Device confirmations in text channels (docs/channels.md#device-confirmations), presented and answered like MCP requests for
/// input (<see cref="ChannelMcpElicitations"/>): where the run's message came from, as a question with Approve once, Approve
/// for this conversation, one choice per folder it can add, and Deny. On a multi-user channel the people present are not
/// all the owner, so it is a notice that only the Harness web UI can answer. Answers go to
/// <see cref="DeviceConfirmationService.AnswerAsync"/> and are never turns or steering.
/// </summary>
internal static class ChannelDeviceConfirmations
{
    // Cloak cuts select labels at 100 characters and reports the selected label as the answer, so a label within it
    // identifies its choice exactly; a folder's label keeps the end of its path, which tells folders apart.
    private const int MaxLabelCharacters = ChannelMcpElicitations.MaxChoiceLabelCharacters;
    private const string FolderPrefix = "Add folder ";

    /// <summary>One choice of a confirmation's question: its decision and, for a folder, the folder.</summary>
    internal sealed record Choice(string Id, string Label, string? Description, string Decision, string? Folder);

    /// <summary>The choices of a confirmation, in the web card's order; a folder whose label another already has is left to the web UI.</summary>
    internal static IReadOnlyList<Choice> Choices(IReadOnlyList<DeviceConfirmationFinding> findings, bool onceOnly)
    {
        var (conversation, folders) = DeviceConfirmationFinding.Scopes(findings, onceOnly);
        var choices = new List<Choice> { new("once", "Approve once", "Run this call once (or type \"yes\")", "once", null) };
        if (conversation)
        {
            // Name the folders the grant covers, as the web card does, when they fit a description.
            var granted = "Also run later deletes inside " + string.Join(", ", DeviceConfirmationFinding.ConversationGrant(findings)) + " here";
            choices.Add(new("conversation", "Approve for this conversation",
                granted.Length <= ChannelPresentationContract.MaxChoiceDescriptionCharacters ? granted : "Also run later deletes in the same folders here",
                "conversation", null));
        }
        var deny = new Choice("decline", "Deny", "Nothing is run (or type \"no\")", "decline", null);
        var labels = new HashSet<string>([.. choices.Select(choice => choice.Label), deny.Label], StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            if (choices.Count == ChannelPresentationContract.MaxQuestionChoices - 1) break;
            var end = folder.Length + FolderPrefix.Length <= MaxLabelCharacters ? null
                : folder[^(MaxLabelCharacters - FolderPrefix.Length - 1)..];
            // Never the second half of a surrogate pair: such a label could not be stored or sent.
            var label = FolderPrefix + (end is null ? folder : "…" + (char.IsLowSurrogate(end[0]) ? end[1..] : end));
            if (labels.Add(label))
                choices.Add(new($"folder-{choices.Count(choice => choice.Folder is not null) + 1}", label,
                    "Run it, and add this folder to the device's approved folders", "folder", folder));
        }
        choices.Add(deny);
        return choices;
    }

    /// <summary>
    /// The choice a reply names: its number or label typed, or a selected control's label (its id when Cloak lost the labels). A typed
    /// "yes" is the smallest approval, for this call alone, and "no" denies it.
    /// </summary>
    internal static Choice? Match(IReadOnlyList<Choice> choices, string? content, bool selected)
    {
        var text = content?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (!selected && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number >= 1 && number <= choices.Count ? choices[number - 1] : null;
        var id = selected ? text : text.ToLowerInvariant() switch { "yes" => "once", "no" => "decline", _ => null };
        return choices.FirstOrDefault(choice => string.Equals(choice.Label, text, StringComparison.OrdinalIgnoreCase))
            ?? choices.FirstOrDefault(choice => choice.Id == id);
    }

    /// <summary>
    /// The outbound message presenting a confirmation: the question, and the notice a multi-user channel gets instead.
    /// </summary>
    internal static (ChannelOutboxStore.ChannelPresentationProjection Question, ChannelOutboxStore.ChannelPresentationProjection Notice)
        Present(DeviceConfirmationService.Created request)
    {
        var node = request.Context.Node;
        var title = TextBounds.Ellipsize($"Confirm on {node}", ChannelPresentationContract.MaxTitleCharacters);
        var deadline = request.ExpiresAt.ToUniversalTime().ToString("HH:mm", CultureInfo.InvariantCulture) + " UTC";
        var reasons = string.Join("\n", request.Findings.Select(finding => "- " + finding.Reason));
        string Prompt(int budget) => TextBounds.Ellipsize(
            $"Harness needs your confirmation before this runs on {node}:\n{TextBounds.Ellipsize(request.Summary, Math.Max(budget / 3, 60))}\n\n{reasons}",
            Math.Max(budget, 100));
        var choices = Choices(request.Findings, request.OnceOnly);
        UserQuestion Ask(string prompt) => new(request.Id.ToString("D"), prompt,
            [.. choices.Select(choice => new UserQuestionChoice(choice.Id, choice.Label, choice.Description))]);
        var budget = Math.Min(ChannelMcpElicitations.MaxQuestionTextCharacters - ChannelPresentationContract.QuestionFallback(Ask(""), channelMessage: true).Length,
            ChannelPresentationContract.MaxQuestionPromptCharacters);
        var question = Ask(Prompt(budget));
        var footer = $"Declined if not answered by {deadline}";
        var asked = new ChannelOutboxStore.ChannelPresentationProjection(
            $"{ChannelPresentationContract.QuestionFallback(question, channelMessage: true)}\n\nIf it is not answered by {deadline}, it is declined and nothing is run. You can also answer it in the Harness web UI.",
            new(ChannelPresentationKind.Question, title,
                TextBounds.Ellipsize($"Harness needs your confirmation before this runs on {node}", ChannelPresentationContract.MaxSummaryCharacters), [],
                Tone: ChannelPresentationTone.Warning, Question: question, Footer: footer));
        var content = $"{Prompt(ChannelMcpElicitations.MaxNoticeMessageCharacters)}\n\nOn a multi-user channel only the owner can answer it, in the Harness web UI. " +
            $"If it is not answered by {deadline}, it is declined and nothing is run.";
        var notice = new ChannelOutboxStore.ChannelPresentationProjection(content, new(ChannelPresentationKind.Notice, title,
            TextBounds.Ellipsize($"{node} needs the owner's confirmation in the Harness web UI", ChannelPresentationContract.MaxSummaryCharacters),
            [new(ChannelPresentationSectionKind.Detail, "Details", content)], Tone: ChannelPresentationTone.Warning, Footer: footer));
        return (asked, notice);
    }

    /// <summary>Whether a request presented in a channel is a device confirmation, in any state.</summary>
    internal static async Task<bool> ExistsAsync(NpgsqlConnection connection, Guid owner, Guid id, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM device_action_confirmations WHERE id=@id AND owner_user_id=@owner)", connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", owner);
        return (bool)(await command.ExecuteScalarAsync(token))!;
    }

    internal static ChannelMcpElicitations.Answer Stale() => ChannelMcpElicitations.Reply("ignored", "stale_device_confirmation",
        "That confirmation is no longer pending: it was already answered, or it expired or was cancelled.", ChannelPresentationTone.Warning, "Device confirmation");

    /// <summary>
    /// Sends a channel answer, after <paramref name="discardAttachments"/>, in one transaction with the event's finish and its
    /// confirming reply, as an MCP answer is (<see cref="ChannelMcpElicitations.ResolveAsync"/>).
    /// </summary>
    internal static async Task<ChannelMcpElicitations.Answer> AnswerAsync(DeviceConfirmationService service, ChannelInboundReceipt receipt,
        Guid conversationId, DeviceConfirmationService.View target, Choice? choice, Func<Task> discardAttachments, CancellationToken token)
    {
        var node = target.Node;
        if (choice is null)
            return ChannelMcpElicitations.Reply("failed", "invalid_device_confirmation_answer",
                $"Harness could not match that answer to the choices of the confirmation for {node}. Answer it in the Harness web UI.",
                ChannelPresentationTone.Error, "Device confirmation");
        bool? finished = null;
        try
        {
            await discardAttachments();
            await service.AnswerAsync(receipt.OwnerUserId, conversationId, target.Id, choice.Decision, choice.Folder, "channel",
                async (connection, transaction, status, recordToken) =>
                {
                    var reply = Confirmation(status, node, choice.Folder);
                    finished = await ChannelInboxStore.FinishWithResponseAsync(connection, transaction, receipt, reply.Status!,
                        reply.Disposition!, reply.Content!, reply.Presentation, recordToken);
                    return finished is true;
                },
                token);
        }
        catch (DeviceConfirmationException exception) when (exception.Code is "not_found" or "confirmation_closed")
        {
            return Stale();
        }
        catch (DeviceConfirmationException exception)
        {
            return ChannelMcpElicitations.Reply("failed", "invalid_device_confirmation_answer",
                $"Harness could not record that answer for {node}: {TextBounds.BoundDiagnostic(exception.Message, 500)}",
                ChannelPresentationTone.Error, $"Confirm on {node}");
        }
        return new(ChannelMcpElicitations.AnswerOutcome.Finished, Finished: finished);

        static ChannelMcpElicitations.Answer Confirmation(string status, string node, string? folder) => status switch
        {
            "approved_once" => ChannelMcpElicitations.Reply("admitted", "device_confirmation_answered", $"Approved once: running it on {node}.",
                ChannelPresentationTone.Success, $"Confirm on {node}"),
            "approved_conversation" => ChannelMcpElicitations.Reply("admitted", "device_confirmation_answered",
                $"Approved for this conversation: running it on {node}.", ChannelPresentationTone.Success, $"Confirm on {node}"),
            "approved_folder" => ChannelMcpElicitations.Reply("admitted", "device_confirmation_answered",
                $"Added {folder} to the approved folders of {node}, and running it.", ChannelPresentationTone.Success, $"Confirm on {node}"),
            _ => ChannelMcpElicitations.Reply("admitted", "device_confirmation_answered", $"Denied: nothing is run on {node}.",
                ChannelPresentationTone.Informational, $"Confirm on {node}")
        };
    }
}
