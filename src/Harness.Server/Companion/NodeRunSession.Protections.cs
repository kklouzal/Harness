using System.Text;
using System.Text.Json.Nodes;

// Device protections (docs/design/device-protections.md): after routing and the policy chain, before anything is journaled or
// sent, a device call that deletes outside the device's approved folders, writes to a protected path or runs a catastrophic
// command waits for the owner's confirmation. A guardrail against accidents, not a sandbox.
internal sealed partial class NodeRunSession
{
    // A submitted terminal line is analysed once its newline arrives; text before it is kept up to this bound, past which the
    // line cannot be checked and asks.
    internal const int MaxPendingTerminalLine = 4096;

    /// <summary>
    /// What one call asks the policy, what its card shows, and what to remember once it may run. <paramref name="Route"/> and
    /// <paramref name="Request"/> carry the directory, shell and destination that were classified, for dispatch to use.
    /// </summary>
    private sealed record ProtectedAction(IReadOnlyList<DeviceActionRequest> Requests, string Summary, Action? Commit = null,
        NodeRoute? Route = null, NodeToolRequest? Request = null, IReadOnlyList<DeviceActionDecision>? Unreadable = null);

    /// <summary>
    /// Whether the call may be dispatched, and with what: <c>Held</c> is the refusal it ends with, otherwise the route and
    /// request to dispatch, with what the policy classified fixed in them. Only cancellation throws.
    /// </summary>
    private async Task<(NodeToolOutcome? Held, NodeRoute Route, NodeToolRequest Request)> ConfirmAsync(NodeTarget target, NodeRoute route,
        NodeToolRequest request, NodeBook book, CancellationToken cancellationToken)
    {
        var device = target.DeviceId!.Value;
        // The policy needs the device's OS and home; a device that left since its preflight cannot run anything either.
        if (Router.GetPresence(device) is not { } presence)
            return (NodeToolOutcome.Failed(NodeReceipts.Offline(target.Label, book.Find(device)?.LastSeenAt, Service.Time.GetUtcNow(), Available(book))),
                route, request);
        if (await ProtectedActionAsync(target, route, request, presence, cancellationToken) is not { } action) return (null, route, request);
        if (action.Requests.Count > 0 || action.Unreadable is { Count: > 0 })
        {
            var folders = await DeviceApprovedFolders.ForCallAsync(Service.ConnectionString, Claim.OwnerUserId, TeamConversation, device, cancellationToken);
            var decision = DeviceActionDecision.Combine([
                .. action.Requests.Select(item => DeviceActionPolicy.Classify(item with { ApprovedFolders = folders })),
                .. action.Unreadable ?? []]);
            if (decision.RequiresConfirmation)
            {
                var outcome = Service.Confirmations is { } confirmations
                    ? await confirmations.RequestAsync(new(Claim.OwnerUserId, Claim.ConversationId, Claim.Id, request.ExecutionId, device, target.Label,
                        request.ToolName), action.Summary, decision, cancellationToken)
                    : new DeviceConfirmationService.Outcome("unavailable");
                if (!outcome.Approved)
                    return (NodeToolOutcome.Failed(DeviceProtectionReceipts.Refused(target.Label, outcome.Status, decision, Available(book),
                        Service.Confirmations?.Timeout)), route, request);
            }
        }
        // Committed before the input is written: if writing fails without saying whether it arrived, the device may have it.
        action.Commit?.Invoke();
        return (null, action.Route ?? route, action.Request ?? request);
    }

    // The requests of one call: the command of exec or a terminal's start, each line a terminal's input submits, or the
    // destination a file tool or a copy writes. Null when nothing is classified, or the call is refused on dispatch anyway.
    private async Task<ProtectedAction?> ProtectedActionAsync(NodeTarget target, NodeRoute route, NodeToolRequest request,
        CompanionDevicePresence presence, CancellationToken cancellationToken)
    {
        DeviceActionRequest Request(string? shell, string? command, string? directory, IReadOnlyList<string> writes) =>
            new(request.ToolName, presence.Os, shell, command, directory, writes, presence.Home, []);
        async Task<(string Destination, ProtectedAction Action)> WriteAsync(string path)
        {
            var destination = await DevicePathAsync(target, path, cancellationToken);
            return (destination, new([Request(null, null, null, [destination])], $"{request.ToolName} {destination}"));
        }
        switch (request.ToolName)
        {
            case ExecTool.Name:
            case ExecInteractiveTool.Name when request.Interactive?.Action == "start":
                {
                    var command = request.ToolName == ExecTool.Name ? request.Command : request.Interactive!.Command;
                    // A shell the device does not have is refused on dispatch, before anything runs.
                    if (command is null || ShellCommand(presence.Shells, route.Arguments.Shell, command).Shell is not { } shell) return null;
                    var (cwd, directory) = await CommandDirectoryAsync(target, route.Arguments, presence, cancellationToken);
                    return new([Request(shell.Name, command, directory.Length == 0 ? null : directory, [])], command,
                        Route: route with { Arguments = route.Arguments with { Shell = shell.Name, Cwd = cwd, Directory = directory } });
                }
            case ExecInteractiveTool.Name when request.Interactive is { Action: not "close" } interactive:
                {
                    if (OpenTerminal(target, interactive) is not { } open) return null;
                    var input = TerminalInput(interactive);
                    if (input.Length == 0) return null;
                    // A line runs when its newline arrives, whichever call sent its text. The terminal's directory after a cd
                    // is unknown here, so a relative target cannot be resolved and asks.
                    var submitted = SubmitTerminalInput(open.Pending, Encoding.UTF8.GetString(input));
                    var reading = ReadTerminalLines(submitted.Lines, open.Shells, open.Aliases, (shell, text) => Request(shell, text, null, []));
                    return new(reading.Requests, string.Join("\n", submitted.Lines.Select(line => line.Text)), () =>
                    {
                        open.Pending = submitted.Pending;
                        open.Shells = reading.Shells;
                        open.Aliases = reading.Aliases;
                    }, Unreadable: reading.Unreadable);
                }
            case FileTools.EditName:
                {
                    var (destination, action) = await WriteAsync(request.EditFile!.Path);
                    return action with { Request = request with { EditFile = request.EditFile with { Path = destination } } };
                }
            case FileTools.CreateName:
                {
                    var (destination, action) = await WriteAsync(request.CreateFile!.Path);
                    return action with { Request = request with { CreateFile = request.CreateFile with { Path = destination } } };
                }
            case NodeTools.CopyName when route.Copy is { To.IsDevice: true } copy:
                {
                    var (destination, action) = await WriteAsync(copy.ToPath);
                    return action with { Route = route with { Copy = copy with { ToPath = destination } } };
                }
            default:
                return null;
        }
    }

    /// <summary>A terminal line not yet submitted: its text after line editing, and whether it outgrew the bound.</summary>
    internal sealed record TerminalPending(string Text, bool Overflow)
    {
        internal static readonly TerminalPending Empty = new("", false);
    }

    internal sealed record TerminalLine(string Text, bool Overflow);

    internal sealed record TerminalSubmission(IReadOnlyList<TerminalLine> Lines, TerminalPending Pending);

    /// <summary>
    /// The lines a terminal input submits, as the terminal's line editor (readline, PSReadLine, the console's or the tty's)
    /// builds them: Enter (CR or LF) and Ctrl+O submit, Ctrl+C ends a line; Backspace and Delete erase a character, Ctrl+U the
    /// line and Ctrl+W a word. Other control keys and escape sequences (arrows, history) stay in the text, which the policy then
    /// cannot read. A line longer than <see cref="MaxPendingTerminalLine"/> keeps its start and is marked as overflowing.
    /// </summary>
    internal static TerminalSubmission SubmitTerminalInput(TerminalPending pending, string input)
    {
        var lines = new List<TerminalLine>();
        var line = new StringBuilder(pending.Text);
        var overflow = pending.Overflow;
        foreach (var character in input)
        {
            switch (character)
            {
                case '\r' or '\n' or '\x0f' or '\x03':
                    if (overflow || !string.IsNullOrWhiteSpace(line.ToString())) lines.Add(new(line.ToString(), overflow));
                    line.Clear();
                    overflow = false;
                    break;
                case '\x7f' or '\b':
                    if (line.Length > 0) line.Length--;
                    break;
                case '\x15':
                    line.Clear();
                    break;
                case '\x17':
                    {
                        var end = line.Length;
                        while (end > 0 && char.IsWhiteSpace(line[end - 1])) end--;
                        while (end > 0 && !char.IsWhiteSpace(line[end - 1])) end--;
                        line.Length = end;
                        break;
                    }
                default:
                    if (line.Length < MaxPendingTerminalLine) line.Append(character);
                    else overflow = true;
                    break;
            }
        }
        return new(lines, new(line.ToString(), overflow));
    }

    /// <summary>What a terminal's submitted lines ask the policy, and the terminal's shells and aliases after them.</summary>
    internal sealed record TerminalReading(IReadOnlyList<DeviceActionRequest> Requests, IReadOnlyList<DeviceActionDecision> Unreadable,
        IReadOnlyList<string> Shells, IReadOnlyList<DeviceAlias> Aliases);

    /// <summary>
    /// Reads submitted lines in order, each with every shell the terminal may be running and the aliases the terminal's start
    /// command and earlier lines defined: a line that uses one is read with its text (device-protections.md "Aliases").
    /// <paramref name="request"/> makes a line's request for one shell.
    /// </summary>
    internal static TerminalReading ReadTerminalLines(IReadOnlyList<TerminalLine> lines, IReadOnlyList<string> shells,
        IReadOnlyList<DeviceAlias> aliases, Func<string, string, DeviceActionRequest> request)
    {
        var requests = new List<DeviceActionRequest>();
        var unreadable = new List<DeviceActionDecision>();
        foreach (var line in lines)
        {
            if (!line.Overflow)
            {
                var read = shells.Select(shell => request(shell, line.Text) with { Aliases = aliases }).ToArray();
                requests.AddRange(read);
                foreach (var item in read) aliases = DeviceActionPolicy.AliasesAfter(item with { Aliases = aliases });
            }
            if (UnreadableTerminalLine(shells, line) is { } decision) unreadable.Add(decision);
            // A line that starts another shell (pwsh in a cmd terminal) makes later lines that shell's too.
            shells = TerminalShells(shells, line.Text);
        }
        return new(requests, unreadable, shells, aliases);
    }

    /// <summary>
    /// Why a submitted line cannot be read before it runs, or null: it outgrew the bound, or a Bash or zsh reading it would
    /// replace it with text from the shell's history (<c>!!</c>, <c>!rm</c>, <c>^a^b</c>).
    /// </summary>
    internal static DeviceActionDecision? UnreadableTerminalLine(IReadOnlyList<string> shells, TerminalLine line) =>
        line.Overflow ? DeviceActionPolicy.TooLongTerminalLine
        : shells.Any(shell => DeviceShellAnalysis.Family(shell).Name is "bash" or "zsh" or "sh") && DeviceShellAnalysis.UsesHistoryExpansion(line.Text)
            ? DeviceActionPolicy.HistoryTerminalLine : null;

    /// <summary>
    /// The shells a terminal's lines are read with after <paramref name="text"/> ran in it: the current ones, and the shell
    /// it starts when its first word names one (pwsh, cmd, bash, wsl …), which then reads the lines that follow.
    /// </summary>
    internal static IReadOnlyList<string> TerminalShells(IReadOnlyList<string> shells, string text)
    {
        var rest = text.TrimStart();
        if (rest.StartsWith('&')) rest = rest[1..].TrimStart(); // PowerShell's call operator
        var first = rest.Length > 0 && rest[0] is '"' or '\''
            ? rest[1..] is var quoted && quoted.IndexOf(rest[0]) is var close and >= 0 ? quoted[..close] : rest[1..]
            : rest.Split([' ', '\t'], 2)[0];
        var name = DeviceShellAnalysis.NativeName(first, windows: true);
        if (name == "wsl") name = "bash";
        return DeviceShellAnalysis.Family(name).Family == DeviceShellFamily.Unreadable && name != "fish"
               || shells.Contains(name, StringComparer.OrdinalIgnoreCase) ? shells : [.. shells, name];
    }
}

/// <summary>The "not run" receipt of a call the device protections held back: what needed the user, and what they can approve.</summary>
internal static class DeviceProtectionReceipts
{
    /// <param name="waited">How long the confirmation waited for an answer, for <c>expired</c>.</param>
    internal static NodeReceipt Refused(string node, string status, DeviceActionDecision decision, IReadOnlyList<string> available,
        TimeSpan? waited = null)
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
            "expired" => (NodeErrors.ConfirmationExpired, $"The user did not answer {(waited is { } time ? $"within {time.TotalSeconds:0} seconds" : "in time")}, so it was treated as declined and nothing was run. "
                + $"Do not repeat it unchanged. {approve} Ask them when they are present, or choose another approach."),
            "unattended" => (NodeErrors.ConfirmationUnavailable, "Nobody can answer in this run (a scheduled run, or a subagent of one), so nothing was run. Tell the user what needs approval: "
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
