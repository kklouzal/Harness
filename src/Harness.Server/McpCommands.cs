using System.Text;

/// <summary>
/// <c>/mcp</c> on every surface (web composer and Cloak, one native command): lists this
/// conversation's MCP servers and switches servers and tools on or off with the same rules as the
/// API (also while the agent works), and reconnects the owner's own session of a server,
/// which reaches neither another owner nor the shared configuration. Not offered in a subagent child
/// transcript (docs/commands.md: only /stop, /status and /help there): its selection is the parent's,
/// and a reconnect replaces the owner's session under the parent run's calls.
/// Dependencies are resolved on first use: the registry is built at startup.
/// </summary>
internal sealed class McpCommands(IServiceProvider services) : ICommandModule
{
    // Below the channel inbox lease, like the other long-running control commands.
    private static readonly TimeSpan ReconnectDeadline = TimeSpan.FromSeconds(90);
    private const int MaximumListedTools = 60;

    private McpStore Store => services.GetRequiredService<McpStore>();
    private McpSelectionStore Selections => services.GetRequiredService<McpSelectionStore>();
    private McpConnectionManager Connections => services.GetRequiredService<McpConnectionManager>();

    public IEnumerable<CommandDefinition> Commands =>
    [
        new("mcp", "List or switch this conversation's MCP servers and tools", CommandKind.Control, RunAsync,
            new("action", "on, off, tools, tool, status or reconnect, then the server (and tool, on or off)",
                "[on|off|tools|tool|status|reconnect] [server] [tool] [on|off]"),
            Availability: (route, _, _) => ValueTask.FromResult(!route.IsSubagentChild),
            HelpSummary: "list or switch MCP servers and tools", LongRunning: true),
    ];

    internal async Task<CommandResult> RunAsync(CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var route = invocation.RequiredRoute;
        var words = (invocation.Arguments ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        try
        {
            return words switch
            {
                [] => await ListAsync(route, invocation.Surface, cancellationToken),
                ["on" or "off", var server] => await SwitchServerAsync(route, server, words[0] == "on", cancellationToken),
                ["tools", var server] => await ToolsAsync(route, server, cancellationToken),
                ["tool", var server, var tool, "on" or "off"] => await SwitchToolAsync(route, server, tool, words[3] == "on", cancellationToken),
                ["status", var server] => await StatusAsync(route, server, invocation.Surface, cancellationToken),
                ["reconnect", var server] => await ReconnectAsync(route, server, cancellationToken),
                _ => CommandResult.Failed("mcp_usage",
                    "Use /mcp, /mcp on|off <server>, /mcp tools <server>, /mcp tool <server> <tool> on|off, /mcp status <server> or /mcp reconnect <server>.")
            };
        }
        catch (McpException failure)
        {
            return CommandResult.Failed("mcp_" + failure.Code, failure.Message);
        }
    }

    private async Task<McpSelectionStore.View> ViewAsync(CommandRoute route, CancellationToken token) =>
        await Selections.GetAsync(route.OwnerUserId, route.ConversationId, (row, own) => Connections.ConsumerStatus(row, route.OwnerUserId, own), token)
            is { } view ? McpEndpoints.Relisting(view, Connections, route.OwnerUserId)
            : throw new McpException("conversation_not_found", "This conversation changed; run the command again.");

    private async Task<CommandResult> ListAsync(CommandRoute route, CommandSurface surface, CancellationToken token)
    {
        var view = await ViewAsync(route, token);
        if (view.Servers.Count == 0)
            return CommandResult.Completed("mcp_servers", "No MCP servers are configured. An Administrator adds one in Settings → MCP servers.");
        var text = new StringBuilder("MCP servers in this conversation:\n");
        foreach (var server in view.Servers)
            text.Append(server.Enabled && server.Status != McpStatus.Disabled ? "● " : "○ ").Append(server.Name).Append(" — ")
                .Append(server.Status == McpStatus.Disabled ? Off(server) : $"{(server.Enabled ? "on" : "off")}, {Label(server.Status)}")
                .Append(OwnerSignIn(surface, server) is null ? "" : " by this channel’s owner")
                .Append($", {server.Tools.Count(tool => tool.Enabled)}/{server.Tools.Count} tools on")
                .Append(server.Tools.Any(tool => tool.Pending) ? ", changes awaiting review in Settings" : "")
                .Append(server.TokenEstimate > 0 ? $", {ApproximateTokens(server.TokenEstimate)}" : "").Append('\n');
        return CommandResult.Completed("mcp_servers", text.ToString().TrimEnd());
    }

    private async Task<CommandResult> ToolsAsync(CommandRoute route, string serverName, CancellationToken token)
    {
        var server = Find(await ViewAsync(route, token), serverName);
        if (server.Tools.Count == 0)
            // A consuming session lists nothing (ledger MM3), so a reconnect from here never would: only an Administrator's Test or Refresh does.
            return CommandResult.Completed("mcp_tools", $"MCP server '{server.Name}' has no approved tools yet. An Administrator lists them with Test or Refresh in Settings → MCP servers.");
        var text = new StringBuilder($"Tools of {server.Name} (server {(server.Status == McpStatus.Disabled ? Off(server) : server.Enabled ? "on" : "off")}):\n");
        foreach (var tool in server.Tools.Take(MaximumListedTools))
            text.Append(tool.Enabled ? "● " : "○ ").Append(tool.Name).Append(tool.ReadOnly ? " (read-only)" : "")
                .Append(tool.Pending ? " (changed, awaiting review)" : "")
                .Append(tool.UnavailableReason is { } reason ? $" — unavailable: {TextBounds.BoundDiagnostic(reason, 160)}" : "").Append('\n');
        if (server.Tools.Count > MaximumListedTools) text.Append($"… and {server.Tools.Count - MaximumListedTools} more (see the MCP panel).\n");
        return CommandResult.Completed("mcp_tools", text.ToString().TrimEnd());
    }

    private async Task<CommandResult> SwitchServerAsync(CommandRoute route, string serverName, bool enabled, CancellationToken token)
    {
        var server = Find(await ViewAsync(route, token), serverName);
        var view = await UpdateAsync(route, [new(server.ServerId, enabled, null)], token);
        return CommandResult.Completed("mcp_server_switched",
            $"MCP server '{server.Name}' is {Effect(enabled, view)}"
            + (enabled && !Find(view, serverName).Tools.Any(tool => tool.Enabled) ? $"; it has no tools yet (/mcp tools {server.Name})." : "."),
            conversationChanged: true);
    }

    private async Task<CommandResult> SwitchToolAsync(CommandRoute route, string serverName, string toolName, bool enabled,
        CancellationToken token)
    {
        var server = Find(await ViewAsync(route, token), serverName);
        var tool = server.Tools.FirstOrDefault(candidate => candidate.Name == toolName || candidate.HarnessName == toolName)
            ?? throw new McpException("tool_not_found", $"MCP server '{server.Name}' has no tool '{TextBounds.BoundDiagnostic(toolName, 80)}'. Use /mcp tools {server.Name}.");
        var view = await UpdateAsync(route, [new(server.ServerId, enabled && !server.Enabled ? true : null, [new(tool.Name, enabled)])], token);
        return CommandResult.Completed("mcp_tool_switched",
            $"{tool.Name} on {server.Name} is {Effect(enabled, view)}."
            + (tool.UnavailableReason is { } reason ? $" It is not advertised: {TextBounds.BoundDiagnostic(reason, 200)}" : ""),
            conversationChanged: true);
    }

    // As the panel says it (McpSelectionDialog): off counts at once, on with the agent's next step or turn.
    private static string Effect(bool enabled, McpSelectionStore.View view) => !enabled ? "off in this conversation; calls are refused from now on"
        : view.ReachesRunningAgent ? "on in this conversation; the running agent gets it at its next step" : "on in this conversation from the next turn";

    private async Task<McpSelectionStore.View> UpdateAsync(CommandRoute route, IReadOnlyList<McpSelectionStore.ServerChange> changes, CancellationToken token) =>
        await Selections.UpdateAsync(route.OwnerUserId, route.ConversationId, changes, (row, own) => Connections.ConsumerStatus(row, route.OwnerUserId, own), token)
            ?? throw new McpException("conversation_not_found", "This conversation changed; run the command again.");

    private async Task<CommandResult> StatusAsync(CommandRoute route, string serverName, CommandSurface surface, CancellationToken token)
    {
        var server = Find(await ViewAsync(route, token), serverName);
        var row = await Store.GetServerAsync(server.ServerId, token)
            ?? throw new McpException("server_not_found", $"MCP server '{serverName}' was removed.");
        return CommandResult.Completed("mcp_status",
            $"{server.Name}: {Label(server.Status)}{((OwnerSignIn(surface, server) ?? server.LastError) is { } error ? $" — {TextBounds.BoundDiagnostic(error, 400)}" : "")}\n" +
            $"{row.ToolCount} tools known, {server.Tools.Count(tool => tool.Enabled)} on here, {row.PendingCount} awaiting review" +
            (row.Config.ProtocolEra is { } era ? $", protocol {era}" : "") + ".");
    }

    private async Task<CommandResult> ReconnectAsync(CommandRoute route, string serverName, CancellationToken token)
    {
        var config = await Store.FindConfigByNameAsync(serverName.ToLowerInvariant(), token)
            ?? throw new McpException("server_not_found", $"No MCP server is named '{TextBounds.BoundDiagnostic(serverName, 40)}'. Use /mcp to list them.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(ReconnectDeadline);
        try { await Connections.ReconnectAsync(config, route.OwnerUserId, deadline.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return CommandResult.Failed("mcp_connect_failed", $"MCP server '{config.Name}' did not connect within {ReconnectDeadline.TotalSeconds:0} s.");
        }
        var row = await Store.GetServerAsync(config.Id, token);
        return CommandResult.Completed("mcp_reconnected",
            $"MCP server '{config.Name}' is connected{(row is null ? "" : $" with {row.ToolCount} tools ({row.PendingCount} awaiting review)")}.",
            conversationChanged: true);
    }

    /// <summary>
    /// On a channel, what a per-account server (docs/mcp.md#per-account-credentials) says while the account the
    /// conversation runs as has not entered its own credential: the person typing may be anyone in the channel, so
    /// "your sign-in" would be wrong. Null on the web (the reader is that account) and wherever the credential is there.
    /// </summary>
    internal static string? OwnerSignIn(CommandSurface surface, McpSelectionStore.ServerView server) =>
        surface == CommandSurface.Channel && server is { PerAccount: true, OwnCredential: false, Status: McpStatus.NeedsAuth }
            ? $"MCP server '{server.Name}' uses per-account credentials, and this channel runs as the account that owns its binding. "
                + "That account enters its own in the Harness web app (Account → MCP servers); until then the server’s tools are not offered here. "
                + "Nobody else’s sign-in is used, whoever is speaking."
            : null;

    /// <summary>
    /// A token estimate as the conversation's MCP panel shows it (web <c>approximateTokens</c> in mcp.ts: the same
    /// whole-number rule, with the same examples in both test suites): the count below 1,000, then thousands with
    /// one decimal (a ".0" dropped) below 100k and whole thousands from there, halves rounding up.
    /// </summary>
    internal static string ApproximateTokens(int tokens)
    {
        if (tokens < 1_000) return $"~{tokens} token{(tokens == 1 ? "" : "s")}";
        if (tokens >= 100_000) return $"~{(tokens + 500L) / 1_000}k tokens";
        var tenths = (tokens + 50) / 100;
        return $"~{tenths / 10}{(tenths % 10 == 0 ? "" : $".{tenths % 10}")}k tokens";
    }

    // Whatever the conversation chose, which is kept and counts again once the server is on.
    private static string Off(McpSelectionStore.ServerView server) => server.Removed ? "removed by an Administrator"
        : $"switched off by an Administrator for every account{(server.Enabled ? ", still chosen here" : "")}";

    // The API's status words (failed covers a retrying server), so /mcp and the panel agree.
    private static string Label(string status) => McpStatus.Wire(status) switch
    {
        null => "not checked",
        "sign_in_required" => "sign-in required",
        "disabled" => "off",
        var wire => wire
    };

    private static McpSelectionStore.ServerView Find(McpSelectionStore.View view, string name) =>
        view.Servers.FirstOrDefault(server => server.Name == name.ToLowerInvariant())
        ?? throw new McpException("server_not_found", $"No MCP server is named '{TextBounds.BoundDiagnostic(name, 40)}'. Use /mcp to list them.");
}
