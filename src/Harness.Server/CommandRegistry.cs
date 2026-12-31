using System.Text.RegularExpressions;
using Npgsql;

// One server-side command registry serves the web composer and channel adapters.
// Feature modules contribute definitions through ICommandModule (DI); the core
// never lists them. Templates (CommandTemplates.cs) join per conversation as turn
// commands below every built-in. Surfaces own authorization (ICommandRouteAuthority),
// turn admission and how a result is shown; handlers own the operation itself.
internal enum CommandSurface { Web, Channel }

// Control commands act immediately (and on channels may overtake queued messages);
// turn commands produce the user's next turn and keep its place in the queue.
internal enum CommandKind { Control, Turn }

internal enum CommandStatus { Completed, Failed, Denied }

internal enum CommandTone { Info, Success, Warning, Error }

// The invoker's current authorized view of the conversation a command acts on.
// Label is what the surface calls it (the binding name on a channel, the title on the web).
internal sealed record CommandRoute(
    Guid OwnerUserId,
    Guid ConversationId,
    Guid AgentId,
    string AgentName,
    string Label,
    ProviderConfig Provider,
    string SelectedModel,
    string? ReasoningEffort,
    bool IsSubagentChild);

// Surface-specific authorization. A mutating handler re-reads it with lockRows inside
// its transaction and compares it with the route it planned against.
internal interface ICommandRouteAuthority
{
    CommandSurface Surface { get; }

    // The invoking owner, known before any read: every read of the route runs in this owner's transaction.
    Guid OwnerUserId { get; }

    Task<CommandRoute?> ReadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        bool lockRows,
        CancellationToken cancellationToken);
}

// Identity of a channel event that invoked a command (null on the web).
internal sealed record ChannelCommandOrigin(
    Guid OwnerUserId,
    Guid AccountId,
    ChannelNativeAddress Address,
    string NativeUserId,
    string EventKey);

// Name is the native option name a channel registers for the single free-text argument.
internal sealed record CommandArgument(string Name, string Description, string Hint);

internal sealed record CommandAlias(string Name, string Description);

internal delegate Task<CommandResult> CommandHandler(
    CommandInvocation invocation, CancellationToken cancellationToken);

internal delegate ValueTask<bool> CommandAvailability(
    CommandRoute route, CommandSurface surface, CancellationToken cancellationToken);

internal enum CommandAuthorization
{
    // The registry reads the route first; no route means the invoker is not authorized.
    Route,
    // The handler authorizes itself and may receive a null route (channel /new answers
    // in a forum parent channel, where no single conversation route exists).
    Handler
}

internal sealed record CommandDefinition(
    string Name,
    string Description,
    CommandKind Kind,
    CommandHandler Handler,
    CommandArgument? Argument = null,
    IReadOnlyList<CommandAlias>? Aliases = null,
    CommandAvailability? Availability = null,
    string? HelpSummary = null,
    CommandAuthorization Authorization = CommandAuthorization.Route,
    CommandTemplate? Template = null,
    // A control command that can take longer than a database round trip (a provider call). It
    // must bound itself below the channel inbox processing lease; channels run it beside their
    // inbox loop so other events are not held behind it.
    bool LongRunning = false)
{
    internal IReadOnlyList<CommandAlias> AliasList => Aliases ?? [];
    internal string Source => Template?.Source ?? CommandSources.BuiltIn;
}

// A feature module's command contribution. Register with
// builder.Services.AddSingleton<ICommandModule, MyCommands>(); names, aliases and
// descriptions are validated once when the registry is constructed.
internal interface ICommandModule
{
    IEnumerable<CommandDefinition> Commands { get; }
}

// RequestKey identifies a retried request (the web request ID, the channel event key).
internal sealed record CommandRequest(
    string Name,
    string? Arguments,
    ChannelCommandOrigin? Channel = null,
    string? RequestKey = null);

internal sealed record CommandInvocation(
    CommandRegistry Registry,
    CommandDefinition Definition,
    CommandRequest Request,
    CommandRoute? Route,
    ICommandRouteAuthority Authority)
{
    internal string? Arguments => Request.Arguments;
    internal ChannelCommandOrigin? Channel => Request.Channel;
    internal CommandSurface Surface => Authority.Surface;
    internal CommandRoute RequiredRoute => Route
        ?? throw new InvalidOperationException("This command requires an authorized route.");
}

// A user turn a command asks its surface to admit. Model applies the template's model
// in the admission transaction; SeparateAgentId runs it in a new conversation of that agent.
// Media are files the turn carries (an MCP prompt's images and audio): the surface stages
// them through its attachment seam, under the per-turn limits, and admits them with the turn.
// Goal is stored in the admission transaction (/goal).
internal sealed record CommandTurn(
    string Content,
    CommandModelSelection? Model = null,
    Guid? SeparateAgentId = null,
    string? SeparateTitle = null,
    IReadOnlyList<CommandTurnMedia>? Media = null,
    ConversationGoalStart? Goal = null);

// FileName is a valid attachment file name; Data is at most AttachmentLimits.MaxFileBytes.
internal sealed record CommandTurnMedia(string FileName, string? MediaType, byte[] Data);

// Expected* are the selection the catalog check planned against; a concurrent change
// makes the admission refuse instead of switching from an unseen selection.
internal sealed record CommandModelSelection(
    Guid ProviderId,
    string ExpectedModel,
    string? ExpectedReasoning,
    string Model);

internal sealed record CommandResult(
    CommandStatus Status,
    string Disposition,
    string? Message,
    CommandTurn? Turn = null,
    Guid? CreatedConversationId = null,
    bool ConversationChanged = false,
    ConversationTurnAdmissionStatus? Contention = null)
{
    // A failure whose disposition names no tone (a usage error, an invalid template, a denied interpolation) is at least a
    // warning: shown as plain information it reads as if the command had worked.
    internal CommandTone Tone => CommandTones.For(Disposition) is var tone && tone == CommandTone.Info && Status == CommandStatus.Failed
        ? CommandTone.Warning : tone;

    internal static CommandResult Completed(string disposition, string message, bool conversationChanged = false) =>
        new(CommandStatus.Completed, disposition, message, ConversationChanged: conversationChanged);

    internal static CommandResult Failed(string disposition, string message) =>
        new(CommandStatus.Failed, disposition, message);

    internal static CommandResult Denied() => new(CommandStatus.Denied, "not_authorized", null);

    internal static CommandResult TurnRequested(CommandTurn turn) =>
        new(CommandStatus.Completed, "command_turn_requested", null, turn);
}

internal static class CommandTones
{
    // One mapping for web notices and channel presentations.
    internal static CommandTone For(string disposition) => disposition switch
    {
        "command_run_cancelled" or "conversation_rotated" or "command_turn_requested"
            or "command_conversation_created" or "command_compaction_started"
            or "command_pull_request_opened" or "command_pull_request_updated" => CommandTone.Success,
        { } value when value.Contains("unavailable", StringComparison.Ordinal)
            || value.Contains("failed", StringComparison.Ordinal) => CommandTone.Error,
        { } value when value.Contains("rejected", StringComparison.Ordinal)
            || value.Contains("busy", StringComparison.Ordinal)
            || value.Contains("changed", StringComparison.Ordinal) => CommandTone.Warning,
        _ => CommandTone.Info
    };
}

internal static class CommandSources
{
    internal const string BuiltIn = "builtin";
    internal const string Global = "global";
    internal const string Workspace = "workspace";
    internal const string OpenCode = "opencode";
    internal const string Claude = "claude";
    internal const string Mcp = "mcp";
}

internal static partial class CommandNames
{
    internal const int MaximumLength = 32;
    internal const int MaximumDescriptionLength = 100;
    internal const int MaximumArgumentsLength = 4_000;

    // Cloak's native command grammar (lowercase a-z, 0-9, _ and -, 1-32), additionally
    // starting with a letter or digit so a name is never only punctuation.
    internal static bool IsValid(string? name) => name is not null && NamePattern().IsMatch(name);

    // "/name" or "/name arguments" (arguments after any whitespace, which may span
    // lines). The name is matched case-insensitively and returned lowercased; empty
    // arguments are null. Text whose first token is not a valid name is not a command.
    internal static bool TryParseInvocation(string? text, out string name, out string? arguments)
    {
        name = string.Empty;
        arguments = null;
        if (text is null) return false;
        var match = InvocationPattern().Match(text);
        if (!match.Success) return false;
        name = match.Groups[1].Value.ToLowerInvariant();
        var rest = match.Groups[2].Success ? match.Groups[2].Value.Trim() : string.Empty;
        arguments = rest.Length == 0 ? null : rest;
        return true;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,31}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^\s*/([A-Za-z0-9][A-Za-z0-9_-]{0,31})(?:\s+(.*))?\s*$",
        RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex InvocationPattern();
}

internal sealed record CommandListing(
    IReadOnlyList<CommandDefinition> Commands,
    IReadOnlyList<CommandDiagnostic> Diagnostics);

internal enum CommandExecutionStatus { Executed, Denied, Unknown, Unavailable, ArgumentsRejected }

internal sealed record CommandExecution(
    CommandExecutionStatus Status,
    CommandDefinition? Definition = null,
    CommandResult? Result = null);

// One native channel registration: a built-in name or alias with at most one
// free-text option. Templates are not registered natively (registration is global
// per bot client); channels parse "/name args" message text for them instead.
internal sealed record ChannelNativeCommand(
    string Name,
    string Description,
    string Kind,
    string? OptionName,
    string? OptionDescription);

internal sealed record ChannelNativeCommandSet(IReadOnlyList<ChannelNativeCommand> Commands)
{
    // Cloak's per-bot cap is 50 registrations; keep headroom for its menu byte bound.
    internal const int Maximum = 40;
}

internal sealed class CommandRegistry
{
    private readonly IReadOnlyList<CommandDefinition> _builtIns;
    private readonly Dictionary<string, CommandDefinition> _byName = new(StringComparer.Ordinal);
    private readonly CommandTemplateCatalog _templates;

    private readonly string _connectionString;

    public CommandRegistry(
        IConfiguration configuration, IEnumerable<ICommandModule> modules, CommandTemplateCatalog templates)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _connectionString = configuration.GetConnectionString("Postgres")
            ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");
        _templates = templates;
        _builtIns = modules.SelectMany(module => module.Commands).ToArray();
        foreach (var definition in _builtIns)
        {
            Validate(definition);
            foreach (var name in definition.AliasList.Select(alias => alias.Name).Prepend(definition.Name))
                if (!_byName.TryAdd(name, definition))
                    throw new InvalidOperationException($"Command name /{name} is registered twice.");
        }
        var native = _builtIns.SelectMany(definition => definition.AliasList
                .Select(alias => (alias.Name, alias.Description))
                .Prepend((definition.Name, definition.Description))
                .Select(entry => new ChannelNativeCommand(entry.Item1, entry.Item2,
                    definition.Kind == CommandKind.Turn ? "turn" : "control",
                    definition.Argument?.Name, definition.Argument?.Description)))
            .ToArray();
        if (native.Length > ChannelNativeCommandSet.Maximum)
            throw new InvalidOperationException(
                $"At most {ChannelNativeCommandSet.Maximum} built-in command names and aliases can be registered natively.");
        NativeChannelCommands = new(native);
    }

    internal IReadOnlyList<CommandDefinition> BuiltIns => _builtIns;

    internal ChannelNativeCommandSet NativeChannelCommands { get; }

    internal bool IsReserved(string name) => _byName.ContainsKey(name);

    internal CommandDefinition? FindBuiltIn(string name) =>
        _byName.TryGetValue(name, out var definition) ? definition : null;

    // Built-ins available here, then this conversation's effective templates by name.
    // A delegated (subagent) child transcript is continued through its parent and runs no
    // turn commands, so its templates and MCP prompts are not resolved at all: no template
    // directory, execution root or prompt listing is read, and nothing can interpolate.
    internal async Task<CommandListing> ListAsync(
        CommandRoute route, CommandSurface surface, CancellationToken cancellationToken)
    {
        var available = new List<CommandDefinition>();
        // Commands that share one availability check (the six coding commands) have it asked once per listing.
        var answers = new Dictionary<CommandAvailability, bool>();
        foreach (var definition in _builtIns)
        {
            if (definition.Availability is { } check)
            {
                if (!answers.TryGetValue(check, out var answer))
                    answers.Add(check, answer = await check(route, surface, cancellationToken));
                if (!answer) continue;
            }
            available.Add(definition);
        }
        if (route.IsSubagentChild) return new(available, []);
        var templates = await _templates.LoadAsync(route, this, cancellationToken);
        foreach (var template in templates.Templates)
        {
            // A subagent template runs in a separate conversation, which a channel binding refuses (CommandExpansion).
            if (surface == CommandSurface.Channel && template.Subagent) continue;
            var definition = templates.Definition(template);
            if (await IsAvailableAsync(definition, route, surface, cancellationToken))
                available.Add(definition);
        }
        return new(available, templates.Diagnostics);
    }

    // Resolves and runs one command for the authority's invoker. kind restricts what
    // this surface accepts here; a command of the other kind is reported as unknown.
    internal async Task<CommandExecution> ExecuteAsync(
        ICommandRouteAuthority authority,
        CommandRequest request,
        CancellationToken cancellationToken,
        CommandKind? kind = null)
    {
        var (name, arguments) = (request.Name, request.Arguments);
        CommandRoute? route;
        await using (var ownerDb = await OwnerDb.ScopeAsync(_connectionString, authority.OwnerUserId, cancellationToken))
            route = await authority.ReadAsync(ownerDb.Connection, ownerDb.Transaction, false, cancellationToken);
        var definition = FindBuiltIn(name);
        if (definition is null)
        {
            if (route is null) return new(CommandExecutionStatus.Denied);
            if (route.IsSubagentChild) return new(CommandExecutionStatus.Unknown);
            definition = await _templates.FindAsync(route, this, name, cancellationToken);
            if (definition is null) return new(CommandExecutionStatus.Unknown);
        }
        // A surface that only accepts one kind here treats the other as not a command.
        if (kind is not null && definition.Kind != kind) return new(CommandExecutionStatus.Unknown);
        if (route is null && definition.Authorization == CommandAuthorization.Route)
            return new(CommandExecutionStatus.Denied, definition);
        if (route is not null && !await IsAvailableAsync(definition, route, authority.Surface, cancellationToken))
            return new(CommandExecutionStatus.Unavailable, definition);
        if (arguments is not null && definition.Argument is null && definition.Template is null)
            return new(CommandExecutionStatus.ArgumentsRejected, definition);
        var result = await definition.Handler(
            new(this, definition, request, route, authority), cancellationToken);
        return new(CommandExecutionStatus.Executed, definition, result);
    }

    // Help text for the commands available in this conversation. The first lines
    // keep the original channel help wording; later built-ins and templates follow.
    internal static string HelpText(CommandListing listing)
    {
        var lines = new List<string> { "Harness commands" };
        foreach (var definition in listing.Commands)
        {
            var usage = "/" + definition.Name
                + string.Concat(definition.AliasList.Select(alias => " or /" + alias.Name))
                + (definition.Argument is null ? string.Empty : " " + definition.Argument.Hint);
            var summary = definition.HelpSummary ?? definition.Description;
            lines.Add($"{usage} — {summary}");
        }
        return string.Join('\n', lines);
    }

    private static async ValueTask<bool> IsAvailableAsync(
        CommandDefinition definition, CommandRoute route, CommandSurface surface,
        CancellationToken cancellationToken) =>
        definition.Availability is null
        || await definition.Availability(route, surface, cancellationToken);

    private static void Validate(CommandDefinition definition)
    {
        if (!CommandNames.IsValid(definition.Name))
            throw new InvalidOperationException($"Command name '{definition.Name}' is invalid.");
        if (!ValidDescription(definition.Description)
            || definition.HelpSummary is not null && !ValidDescription(definition.HelpSummary))
            throw new InvalidOperationException($"Command /{definition.Name} needs a 1-100 character description.");
        if (definition.Template is not null)
            throw new InvalidOperationException($"Command /{definition.Name} is a template, not a built-in.");
        if (definition.Argument is { } argument
            && (!CommandNames.IsValid(argument.Name) || !ValidDescription(argument.Description)
                || !ValidDescription(argument.Hint)))
            throw new InvalidOperationException($"Command /{definition.Name} has an invalid argument declaration.");
        foreach (var alias in definition.AliasList)
            if (!CommandNames.IsValid(alias.Name) || !ValidDescription(alias.Description))
                throw new InvalidOperationException($"Command /{definition.Name} has an invalid alias.");
        if (definition.LongRunning && definition.Kind != CommandKind.Control)
            throw new InvalidOperationException($"Command /{definition.Name}: only control commands are long-running.");
    }

    private static bool ValidDescription(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= CommandNames.MaximumDescriptionLength
        && value == value.Trim() && TextBounds.IsPersistable(value);
}
