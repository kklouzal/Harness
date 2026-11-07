using System.Text;
using System.Text.Json.Nodes;

// Device protections (docs/design/device-protections.md): after routing and the policy chain, before anything is journaled or
// sent, a device call that deletes outside the device's approved folders, writes to a protected path or runs a catastrophic
// command waits for the owner's confirmation. A guardrail against accidents, not a sandbox.
internal sealed partial class NodeRunSession
{
    // A submitted terminal line is analysed once its newline arrives; text before it is kept up to this bound.
    internal const int MaxPendingTerminalLine = 4096;

    /// <summary>What one call asks the policy, what its card shows, and what to remember once it may run.</summary>
    private sealed record ProtectedAction(IReadOnlyList<DeviceActionRequest> Requests, string Summary, Action? Commit = null);

    /// <summary>Null when the call may be dispatched; otherwise the refusal it ends with. Only cancellation throws.</summary>
    private async Task<NodeToolOutcome?> ConfirmAsync(NodeTarget target, NodeRoute route, NodeToolRequest request, NodeBook book,
        CancellationToken cancellationToken)
    {
        var device = target.DeviceId!.Value;
        // The policy needs the device's OS and home; a device that left since its preflight cannot run anything either.
        if (Router.GetPresence(device) is not { } presence)
            return NodeToolOutcome.Failed(NodeReceipts.Offline(target.Label, book.Find(device)?.LastSeenAt, Service.Time.GetUtcNow(), Available(book)));
        if (await ProtectedActionAsync(target, route, request, presence, cancellationToken) is not { } action) return null;
        if (action.Requests.Count > 0)
        {
            var folders = await DeviceApprovedFolders.ForCallAsync(Service.ConnectionString, Claim.OwnerUserId, Claim.ConversationId, device, cancellationToken);
            var decision = DeviceActionDecision.Combine([.. action.Requests.Select(item => DeviceActionPolicy.Classify(item with { ApprovedFolders = folders }))]);
            if (decision.RequiresConfirmation)
            {
                var outcome = Service.Confirmations is { } confirmations
                    ? await confirmations.RequestAsync(new(Claim.OwnerUserId, Claim.ConversationId, Claim.Id, request.ExecutionId, device, target.Label,
                        request.ToolName), action.Summary, decision, cancellationToken)
                    : new DeviceConfirmationService.Outcome("unavailable");
                if (!outcome.Approved)
                    return NodeToolOutcome.Failed(DeviceProtectionReceipts.Refused(target.Label, outcome.Status, decision, Available(book)));
            }
        }
        action.Commit?.Invoke();
        return null;
    }

    // The requests of one call: the command of exec or a terminal's start, each line a terminal's input submits, or the
    // destination a file tool or a copy writes. Null when nothing is classified, or the call is refused on dispatch anyway.
    private async Task<ProtectedAction?> ProtectedActionAsync(NodeTarget target, NodeRoute route, NodeToolRequest request,
        CompanionDevicePresence presence, CancellationToken cancellationToken)
    {
        DeviceActionRequest Request(string? shell, string? command, string? directory, IReadOnlyList<string> writes) =>
            new(request.ToolName, presence.Os, shell, command, directory, writes, presence.Home, []);
        async Task<ProtectedAction> WriteAsync(string path)
        {
            var destination = await DevicePathAsync(target, path, cancellationToken);
            return new([Request(null, null, null, [destination])], $"{request.ToolName} {destination}");
        }
        switch (request.ToolName)
        {
            case ExecTool.Name:
            case ExecInteractiveTool.Name when request.Interactive?.Action == "start":
                {
                    var command = request.ToolName == ExecTool.Name ? request.Command : request.Interactive!.Command;
                    // A shell the device does not have is refused on dispatch, before anything runs.
                    if (command is null || ShellCommand(presence.Shells, route.Arguments.Shell, command).Shell is not { } shell) return null;
                    var (_, directory) = await CommandDirectoryAsync(target, route.Arguments, presence, cancellationToken);
                    return new([Request(shell.Name, command, directory.Length == 0 ? null : directory, [])], command);
                }
            case ExecInteractiveTool.Name when request.Interactive is { Action: not "close" } interactive:
                {
                    if (OpenTerminal(target, interactive) is not { } open) return null;
                    var input = TerminalInput(interactive);
                    if (input.Length == 0) return null;
                    // A line runs when its newline arrives, whichever call sent its text. The terminal's directory after a cd
                    // is unknown here, so a relative target cannot be resolved and asks.
                    var parts = (open.PendingLine + Encoding.UTF8.GetString(input)).Split(['\r', '\n']);
                    var lines = parts[..^1].Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();
                    var pending = parts[^1].Length > MaxPendingTerminalLine ? parts[^1][^MaxPendingTerminalLine..] : parts[^1];
                    return new([.. lines.Select(line => Request(open.Shell, line, null, []))], string.Join("\n", lines), () => open.PendingLine = pending);
                }
            case FileTools.EditName:
                return await WriteAsync(request.EditFile!.Path);
            case FileTools.CreateName:
                return await WriteAsync(request.CreateFile!.Path);
            case NodeTools.CopyName when route.Copy is { To.IsDevice: true } copy:
                return await WriteAsync(copy.ToPath);
            default:
                return null;
        }
    }
}

/// <summary>The "not run" receipt of a call the device protections held back: what needed the user, and what they can approve.</summary>
internal static class DeviceProtectionReceipts
{
    internal static NodeReceipt Refused(string node, string status, DeviceActionDecision decision, IReadOnlyList<string> available)
    {
        var findings = DeviceConfirmationFinding.From(decision);
        var (conversation, folders) = DeviceConfirmationFinding.Scopes(findings, decision.OnceOnly);
        var shown = folders.Count == 0 ? null : string.Join(", ", folders.Take(3)) + (folders.Count > 3 ? ", …" : "");
        var approve = decision.OnceOnly ? "The user can only approve it once, on its confirmation card in Harness."
            : $"The user can approve it once{(conversation ? ", for this conversation" : "")}"
              + (shown is null ? "." : $", or add a folder ({shown}) to the device's approved folders in Devices.");
        var (code, outcome) = status switch
        {
            "declined" => (NodeErrors.ConfirmationDeclined, "The user declined it, so nothing was run. Do not repeat it unchanged: ask the user, or choose another approach."),
            "expired" => (NodeErrors.ConfirmationExpired, $"Nobody answered its confirmation in time, so nothing was run. {approve} Ask them when they are present, or choose another approach."),
            "unattended" => (NodeErrors.ConfirmationUnavailable, "Nobody can answer in this run (a scheduled run or a subagent), so nothing was run. Tell the user what needs approval: "
                + (decision.OnceOnly || shown is null
                    ? "it can run only from a conversation where they approve it."
                    : $"they can run it from a conversation and approve it there, or add a folder ({shown}) to the device's approved folders in Devices.")),
            "limit" => (NodeErrors.ConfirmationLimit, $"This conversation already has {DeviceConfirmationService.MaxPendingPerConversation} confirmations waiting, so nothing was run. Wait until the user answers them."),
            _ => (NodeErrors.ConfirmationUnavailable, "Its confirmation ended before an answer (Harness is stopping), so nothing was run. Try again later, or tell the user."),
        };
        var reasons = string.Join(" ", findings.Select(finding => finding.Reason));
        var details = new JsonObject
        {
            ["status"] = status,
            // Every finding the policy made; a card lists at most eight, the last of them counting the rest.
            ["finding_count"] = decision.Count,
            ["findings"] = new JsonArray([.. findings.Select(finding => (JsonNode)new JsonObject
            {
                ["kind"] = finding.Kind,
                ["reason"] = finding.Reason,
                ["targets"] = new JsonArray([.. finding.Targets.Select(target => (JsonNode)JsonValue.Create(target))]),
                ["folder_choices"] = new JsonArray([.. finding.FolderChoices.Select(folder => (JsonNode)JsonValue.Create(folder))])
            })])
        };
        return NodeReceipts.Refusal(node, code, $"On {node}, this call needs the user's confirmation. {outcome} Why: {reasons}", available) with { Confirmation = details };
    }
}
