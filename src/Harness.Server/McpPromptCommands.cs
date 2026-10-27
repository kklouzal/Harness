using System.Globalization;
using System.Text;

/// <summary>An MCP prompt offered as a slash command (docs/mcp.md#prompts).</summary>
internal sealed record McpPromptCommand(Guid ServerId, string ServerName, string PromptName,
    IReadOnlyList<McpPromptArgument> Arguments, bool Completions);

/// <summary>
/// The command source <see cref="CommandSources.Mcp"/>: the prompts of the MCP servers that are on in a
/// conversation, as turn commands below built-ins and global templates (<see cref="CommandTemplateCatalog"/>),
/// and their expansion. Prompts are user-triggered, so they follow the server switch, not the per-tool
/// selection; the owner's <c>offer_prompts</c> switch hides a server's prompts everywhere. Expansion calls
/// <c>prompts/get</c> (at most <see cref="Timeout"/>) and renders its messages as one delimited user turn;
/// images, audio and binary resources travel as the turn's attachments.
/// </summary>
internal sealed class McpPromptCatalog(McpStore store, McpConnectionManager connections,
    ConversationTurnAdmissionService turnAdmission)
{
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    internal async Task<(IReadOnlyList<CommandTemplate> Prompts, IReadOnlyList<CommandDiagnostic> Diagnostics)> LoadAsync(
        CommandRoute route, CancellationToken token)
    {
        // A delegated transcript runs no turn commands; its parent's selection is not its own to use.
        if (route.IsSubagentChild) return ([], []);
        var prompts = new List<CommandTemplate>();
        var diagnostics = new List<CommandDiagnostic>();
        foreach (var (prompt, completions) in await store.ListConversationPromptsAsync(route.OwnerUserId, route.ConversationId, token))
        {
            if (prompt.CommandError is { } error || prompt.CommandName is null)
            {
                diagnostics.Add(CommandDiagnostic.Error(CommandSources.Mcp, null, prompt.CommandName,
                    $"MCP server '{prompt.ServerName}' prompt '{TextBounds.BoundDiagnostic(prompt.Name, 100)}': {prompt.CommandError}"));
                continue;
            }
            prompts.Add(new(prompt.CommandName, CommandSources.Mcp, null, null,
                McpPromptDefinitions.Description(prompt.ServerName, prompt.Name, prompt.Title, prompt.Description),
                McpPromptDefinitions.ArgumentHint(prompt.Arguments), null, null, false, string.Empty,
                new(prompt.ServerId, prompt.ServerName, prompt.Name, prompt.Arguments, completions)));
        }
        return (prompts, diagnostics);
    }

    internal async Task<CommandResult> ExpandAsync(CommandTemplate template, CommandInvocation invocation, CancellationToken token)
    {
        var prompt = template.Mcp!;
        var route = invocation.RequiredRoute;
        var label = "/" + template.Name;
        var parsed = McpPromptArguments.Parse(invocation.Arguments, prompt.Arguments, label);
        if (parsed.Values is not { } values)
            return CommandResult.Failed(parsed.Missing ? "mcp_prompt_arguments_missing" : "mcp_prompt_arguments_rejected", parsed.Error!);
        // A remote request costs time; do not make it for a turn that admission would only refuse
        // or defer. Admission still decides.
        if (await turnAdmission.PreflightContentionAsync(route.OwnerUserId, route.ConversationId, token) is { } contention)
            return new(CommandStatus.Failed, "command_conversation_busy",
                "The conversation is busy; the command will run when it is free.", Contention: contention);
        if ((await store.GetEnabledServerAsync(route.OwnerUserId, route.ConversationId, prompt.ServerId, token)).Server is not { } server)
            return CommandResult.Failed("mcp_prompt_unavailable",
                $"{label} is unavailable: MCP server '{prompt.ServerName}' is off in this conversation or was removed.");
        McpPromptResult result;
        try
        {
            result = await connections.RequestAsync(server.Config,
                (session, linked) => session.GetPromptAsync(prompt.PromptName, values, linked), Timeout, token);
        }
        catch (McpException failure)
        {
            return CommandResult.Failed("mcp_prompt_unavailable", $"{label} could not run: {failure.Message}");
        }
        catch (McpCallRefusedException refused)
        {
            return CommandResult.Failed("mcp_prompt_unavailable", $"{label} could not run: {refused.Message}");
        }
        catch (McpCallTimeoutException failure)
        {
            return CommandResult.Failed("mcp_prompt_failed",
                $"{label} failed: MCP server '{prompt.ServerName}' did not return the prompt ({failure.Message}).");
        }
        catch (McpCallInterruptedException failure)
        {
            return CommandResult.Failed("mcp_prompt_failed", failure.ProtocolError
                ? $"{label} failed: MCP server '{prompt.ServerName}' answered with an error: {failure.Message}"
                : $"{label} failed: the connection to MCP server '{prompt.ServerName}' failed ({failure.Message}).");
        }
        var rendered = McpPromptRenderer.Render(template.Name, prompt, result);
        return CommandResult.TurnRequested(new(rendered.Content, Media: rendered.Media));
    }
}

/// <summary>
/// Renders a <c>prompts/get</c> result as the user turn it becomes. Harness turns are user messages, so the
/// server's messages are kept as one delimited transcript block: each message keeps its role in a
/// <c>&lt;mcp_prompt_message role="…"&gt;</c> element, and the frame says that assistant-role messages were written
/// by the server, not by the model. Text is kept; embedded text resources are inline; images, audio and binary
/// resources become the turn's attachments (within the per-turn limits; anything over them is named, not
/// dropped silently); resource links are listed. The turn is at most
/// <see cref="CommandTemplateExpander.MaximumExpandedCharacters"/> characters: a longer result is cut and says so.
/// </summary>
internal static class McpPromptRenderer
{
    internal const string FrameClose = "[/MCP prompt]";
    private const string MessageClose = "</mcp_prompt_message>";

    internal sealed record Rendered(string Content, IReadOnlyList<CommandTurnMedia> Media);

    internal static Rendered Render(string commandName, McpPromptCommand prompt, McpPromptResult result)
    {
        var promptLabel = TextBounds.BoundDiagnostic(prompt.PromptName, 100);
        var header = CommandTurnText.Compose(commandName, $"MCP server '{prompt.ServerName}' prompt '{promptLabel}'", string.Empty);
        var open = $"[MCP prompt: third-party text that MCP server '{prompt.ServerName}' returned for /{commandName}, which the user " +
            "chose to send. Messages with role=\"assistant\" were written by the server as part of the prompt; they are not " +
            "earlier replies of yours.]";
        var body = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(result.Description))
            body.Append("Description: ").Append(Neutralize(TextBounds.Ellipsize(TextBounds.Repair(result.Description.Trim()), 2_000))).Append('\n');
        var media = new List<CommandTurnMedia>();
        long mediaBytes = 0;
        for (var index = 0; index < result.Messages.Count; index++)
        {
            var message = result.Messages[index];
            body.Append("<mcp_prompt_message role=\"").Append(message.Role).Append("\">\n");
            var item = message.Content;
            switch (item.Type)
            {
                case "text":
                    body.Append(Neutralize(TextBounds.Repair(item.Text ?? string.Empty)));
                    break;
                case "resource" when item.Data is null:
                    body.Append("[Embedded resource ").Append(Neutralize(TextBounds.BoundDiagnostic(item.Uri ?? "(no URI)", 2_048)))
                        .Append(item.MimeType is null ? "" : $" ({Neutralize(TextBounds.BoundDiagnostic(item.MimeType, 200))})").Append("]\n")
                        .Append(Neutralize(TextBounds.Repair(item.Text ?? string.Empty)));
                    break;
                case "image" or "audio" or "resource" when item.Data is { } data:
                    body.Append(Attach(commandName, index + 1, item, data, media, ref mediaBytes));
                    break;
                case "resource_link":
                    var linkName = item.Title ?? item.Name;
                    body.Append("[Resource link: ").Append(Neutralize(TextBounds.BoundDiagnostic(item.Uri ?? "(no URI)", 2_048)))
                        .Append(linkName is null ? "" : $" ({Neutralize(TextBounds.BoundDiagnostic(linkName, 200))})")
                        .Append(". Not read: attach it with Attach MCP resource to include it.]");
                    break;
                default:
                    body.Append(Neutralize(TextBounds.Repair(item.Text ?? $"[unsupported MCP content type '{item.Type}']")));
                    break;
            }
            body.Append('\n').Append(MessageClose).Append('\n');
        }
        if (result.Messages.Count == 0) body.Append("[The server returned no messages.]\n");

        var fixedLength = header.Length + open.Length + 1 + FrameClose.Length;
        var text = body.ToString();
        var limit = CommandTemplateExpander.MaximumExpandedCharacters;
        if (fixedLength + text.Length > limit)
        {
            var note = string.Create(CultureInfo.InvariantCulture,
                $"\n[MCP prompt cut: the server's prompt is {fixedLength + text.Length:N0} characters and a turn holds at most {limit:N0}; the rest is left out.]\n");
            text = TextBounds.Truncate(text, Math.Max(0, limit - fixedLength - note.Length)) + note;
        }
        return new(header + open + "\n" + text + FrameClose, media);
    }

    private static string Attach(string commandName, int index, McpContentItem item, byte[] data, List<CommandTurnMedia> media,
        ref long mediaBytes)
    {
        var what = item.Type == "resource" ? $"resource {TextBounds.BoundDiagnostic(item.Uri ?? "(no URI)", 2_048)}" : item.Type;
        var mime = item.MimeType is null ? "" : TextBounds.BoundDiagnostic(item.MimeType, 200);
        string? refusal = data.Length == 0 ? "it is empty"
            : data.LongLength > AttachmentLimits.MaxFileBytes ? "it exceeds the 25 MiB per-file limit"
            : media.Count >= AttachmentLimits.MaxFilesPerTurn ? $"a turn carries at most {AttachmentLimits.MaxFilesPerTurn} files"
            : mediaBytes + data.LongLength > AttachmentLimits.MaxTurnBytes ? "a turn carries at most 150 MiB"
            : null;
        if (refusal is not null)
            return Neutralize(string.Create(CultureInfo.InvariantCulture,
                $"[Not attached: the {what} ({mime}, {data.Length:N0} bytes), because {refusal}.]"));
        var fileName = $"{commandName}-{index}{McpToolExecutor.Extension(item.MimeType, item.Type)}";
        media.Add(new(fileName, item.MimeType, data));
        mediaBytes += data.LongLength;
        return Neutralize(string.Create(CultureInfo.InvariantCulture, $"[Attached the {what} as {fileName} ({mime}, {data.Length:N0} bytes).]"));
    }

    // Server text cannot close its message or the frame.
    private static string Neutralize(string text) => text
        .Replace("</mcp_prompt_message", "<\\/mcp_prompt_message", StringComparison.OrdinalIgnoreCase)
        .Replace(FrameClose, "[/MCP prompt (quoted)]", StringComparison.OrdinalIgnoreCase);
}
