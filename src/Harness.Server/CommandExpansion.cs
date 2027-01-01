using System.Diagnostics;
using System.Text;
using Npgsql;

// Argument splitting. Tokens are separated by whitespace. A token that starts with
// " or ' runs to the next matching quote that is followed by whitespace or the end;
// the quotes are removed and the text between them (spaces included) is one token.
// A quote that is not at a token start, or has no such closing quote, is an ordinary
// character, so `don't stop` is two tokens and an unbalanced `"draft` stays literal.
// There are no escapes. Examples: `a "b c" d` -> [a, b c, d]; `'it's here'` -> [it's here].
internal static class CommandArguments
{
    internal static IReadOnlyList<string> Split(string? arguments)
    {
        var tokens = new List<string>();
        if (arguments is null) return tokens;
        var index = 0;
        while (index < arguments.Length)
        {
            while (index < arguments.Length && char.IsWhiteSpace(arguments[index])) index++;
            if (index >= arguments.Length) break;
            var quote = arguments[index];
            if (quote is '"' or '\'')
            {
                var close = index + 1;
                while ((close = arguments.IndexOf(quote, close)) >= 0
                       && close + 1 < arguments.Length && !char.IsWhiteSpace(arguments[close + 1]))
                    close++;
                if (close > index)
                {
                    tokens.Add(arguments[(index + 1)..close]);
                    index = close + 1;
                    continue;
                }
            }
            var end = index;
            while (end < arguments.Length && !char.IsWhiteSpace(arguments[end])) end++;
            tokens.Add(arguments[index..end]);
            index = end;
        }
        return tokens;
    }
}

// The template body grammar, scanned once and never re-scanned after substitution,
// so argument text cannot introduce placeholders or shell interpolation:
//   $ARGUMENTS      the raw argument text (trimmed; empty when none)
//   $1 ... $99      the n-th argument token; the highest-numbered placeholder in the
//                   template takes that token and every later one, joined by single
//                   spaces; a missing token is empty
//   !`command`      runs `command` (one line, no backticks) in the sandbox and is
//                   replaced by a delimited record of the command and its output
// A body with no placeholder that receives arguments gets them appended after a
// blank line. Inside !`...` the placeholders are not substituted: the command sees
// the arguments as shell positional parameters ("$1", "$@") and $ARGUMENTS as a
// shell variable, so argument text is data to the shell, never command text.
internal static class CommandTemplateText
{
    internal abstract record Segment;
    internal sealed record Literal(string Text) : Segment;
    // Index 0 is $ARGUMENTS.
    internal sealed record Placeholder(int Index) : Segment;
    internal sealed record Interpolation(string Command) : Segment;

    internal static string? Validate(string body)
    {
        var segments = Parse(body, out var error);
        if (error is not null) return error;
        var interpolations = segments.OfType<Interpolation>().ToArray();
        if (interpolations.Length > CommandTemplateParser.MaximumInterpolations)
            return $"The template runs {interpolations.Length} shell commands; at most {CommandTemplateParser.MaximumInterpolations} are allowed.";
        return interpolations.FirstOrDefault(item =>
                item.Command.Length > CommandTemplateParser.MaximumInterpolationLength) is { }
            ? $"An interpolated command exceeds {CommandTemplateParser.MaximumInterpolationLength} characters."
            : null;
    }

    internal static IReadOnlyList<Segment> Parse(string body, out string? error)
    {
        error = null;
        var segments = new List<Segment>();
        var literal = new StringBuilder();
        void Flush()
        {
            if (literal.Length == 0) return;
            segments.Add(new Literal(literal.ToString()));
            literal.Clear();
        }
        var index = 0;
        while (index < body.Length)
        {
            var character = body[index];
            if (character == '!' && index + 1 < body.Length && body[index + 1] == '`')
            {
                var close = body.IndexOfAny(['`', '\n'], index + 2);
                if (close < 0 || body[close] == '\n')
                {
                    error = "An interpolated command !`...` is not closed with a backtick on the same line.";
                    return segments;
                }
                var command = body[(index + 2)..close].Trim();
                if (command.Length == 0)
                {
                    error = "An interpolated command !`...` is empty.";
                    return segments;
                }
                Flush();
                segments.Add(new Interpolation(command));
                index = close + 1;
                continue;
            }
            if (character == '$')
            {
                if (string.CompareOrdinal(body, index + 1, "ARGUMENTS", 0, 9) == 0)
                {
                    Flush();
                    segments.Add(new Placeholder(0));
                    index += 10;
                    continue;
                }
                var digits = 0;
                while (index + 1 + digits < body.Length && char.IsAsciiDigit(body[index + 1 + digits]) && digits < 3)
                    digits++;
                if (digits is 1 or 2 && body[index + 1] != '0')
                {
                    Flush();
                    segments.Add(new Placeholder(int.Parse(body.AsSpan(index + 1, digits), System.Globalization.CultureInfo.InvariantCulture)));
                    index += 1 + digits;
                    continue;
                }
            }
            literal.Append(character);
            index++;
        }
        Flush();
        return segments;
    }
}

internal sealed record CommandInterpolationRequest(
    Guid OwnerUserId,
    Guid AgentId,
    Guid ConversationId,
    string CommandName,
    string TemplateSource,
    string Command);

internal sealed record CommandInterpolationDecision(bool Allowed, string? Reason = null)
{
    internal static readonly CommandInterpolationDecision Allow = new(true);
}

// The policy seam for template shell interpolation. Every interpolated command is
// evaluated here before any of a template's commands runs; one denial refuses the
// whole command.
internal interface ICommandInterpolationPolicy
{
    ValueTask<CommandInterpolationDecision> EvaluateAsync(
        CommandInterpolationRequest request, CancellationToken cancellationToken);
}

// Interpolated commands are shell commands in the conversation's execution root, so
// the same dispatch policies as an exec call decide them (deny rules, plan mode).
// Resolved on first use: the registry is built at startup (adapter discovery), before
// database and workspace configuration are needed.
internal sealed class ToolPolicyCommandInterpolationPolicy(IServiceProvider services) : ICommandInterpolationPolicy
{
    public async ValueTask<CommandInterpolationDecision> EvaluateAsync(
        CommandInterpolationRequest request, CancellationToken cancellationToken)
    {
        var policies = services.GetRequiredService<ToolCallPolicyChain>();
        var roots = services.GetRequiredService<ExecutionRootResolver>();
        var root = await roots.ResolveAsync(request.OwnerUserId, request.AgentId, request.ConversationId, cancellationToken);
        var decision = await policies.EvaluateAsync(
            new(request.OwnerUserId, request.AgentId, request.ConversationId, root.ServerPath, root.ProjectId, root.Mode),
            new(ExecTool.Name, request.Command, []), cancellationToken);
        return decision.Refusal is { } refusal
            ? new(false, refusal.Error)
            : CommandInterpolationDecision.Allow;
    }
}

internal sealed record CommandInterpolationRecord(string Command, string Status, string Output);

internal sealed record CommandInterpolationOutcome(
    IReadOnlyList<CommandInterpolationRecord> Records,
    string? DeniedReason = null,
    string? Failure = null);

// Runs a template's !`...` commands one after another through the owner's exec runtime
// (the sandbox, environment and output handling of the `exec` tool). Each command has its
// own timeout inside one total budget; a command that cannot start in the remaining budget
// is recorded as not run. The commands share one foreground scope, which is always closed
// and joined afterwards, under one lease that may start the owner's Pod.
internal sealed class CommandInterpolationRunner(
    IOwnerRuntimes owners,
    ICommandInterpolationPolicy policy,
    ILogger<CommandInterpolationRunner> logger)
{
    internal static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan DefaultTotalBudget = TimeSpan.FromSeconds(60);
    // Per-command timeout and total budget; the Cloak inbox lease (2 minutes) bounds the total.
    internal TimeSpan CommandTimeout { get; init; } = DefaultCommandTimeout;
    internal TimeSpan TotalBudget { get; init; } = DefaultTotalBudget;
    internal static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(35);
    internal const int MaximumOutputCharacters = 8_000;

    internal async Task<CommandInterpolationOutcome> RunAsync(
        CommandRoute route,
        CommandExecutionRoot root,
        CommandTemplate template,
        IReadOnlyList<string> commands,
        IReadOnlyList<string> tokens,
        string? arguments,
        CancellationToken cancellationToken)
    {
        foreach (var command in commands)
        {
            // The single policy call site for template interpolation.
            var decision = await policy.EvaluateAsync(new(
                route.OwnerUserId, route.AgentId, route.ConversationId, template.Name,
                template.Path ?? template.Source, command), cancellationToken);
            if (!decision.Allowed)
                return new([], DeniedReason: $"`{command}` is denied" +
                    (decision.Reason is null ? "." : ": " + decision.Reason));
        }
        var records = new List<CommandInterpolationRecord>();
        var scope = Guid.NewGuid();
        var clock = Stopwatch.StartNew();
        string? failure = null;
        OwnerRuntimeLease lease;
        try { lease = await owners.AcquireAsync(route.OwnerUserId, OwnerRuntimePurpose.Command, cancellationToken); }
        catch (OwnerRuntimeUnavailableException unavailable)
        {
            return new(records, Failure: $"The template's commands were not run: {unavailable.Message}");
        }
        var runtime = lease.Runtime;
        try
        {
            foreach (var command in commands)
            {
                var remaining = TotalBudget - clock.Elapsed;
                if (remaining < TimeSpan.FromSeconds(1))
                {
                    records.Add(new(command, $"not run: the {TotalBudget.TotalSeconds:0} s interpolation budget was used up", string.Empty));
                    continue;
                }
                var timeout = TimeSpan.FromSeconds(Math.Floor(Math.Min(CommandTimeout.TotalSeconds, remaining.TotalSeconds)));
                var script = Script(command, tokens, arguments);
                ExecTool.ExecResult result;
                try
                {
                    result = await runtime.ExecuteAsync(root.Root.Descriptor, scope, script, timeout,
                        Guid.NewGuid(), cancellationToken);
                }
                catch (ForegroundDispatchRejectedException exception)
                {
                    failure = $"`{command}` was rejected before dispatch ({TextBounds.BoundDiagnostic(exception.Message, 300)}).";
                    break;
                }
                catch (ForegroundSettlementException exception)
                {
                    failure = $"`{command}` could not be confirmed as settled ({TextBounds.BoundDiagnostic(exception.Message, 300)}).";
                    break;
                }
                records.Add(new(command, Status(result, timeout), Output(result)));
            }
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(CleanupTimeout);
            try { await runtime.CloseInteractiveSessionsAsync(root.AgentId, scope, cleanup.Token); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning(exception, "Command interpolation scope {Scope} could not be joined", scope);
                failure ??= "The interpolated commands' execution scope could not be closed and joined; their settlement is unconfirmed.";
            }
            await lease.DisposeAsync();
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(records, Failure: failure);
    }

    // Arguments become positional parameters and $ARGUMENTS through single-quoted
    // shell words, which bash never expands.
    internal static string Script(string command, IReadOnlyList<string> tokens, string? arguments)
    {
        var builder = new StringBuilder("set --");
        foreach (var token in tokens) builder.Append(' ').Append(Quote(token));
        builder.Append("\nARGUMENTS=").Append(Quote(arguments ?? string.Empty)).Append('\n').Append(command);
        return builder.ToString();
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string Status(ExecTool.ExecResult result, TimeSpan timeout) => result.Status switch
    {
        "succeeded" or "failed" => $"exit {result.ExitCode}",
        "timed_out" => $"timed out after {timeout.TotalSeconds:0} s",
        "cancelled" => "cancelled",
        _ => "could not run: " + TextBounds.BoundDiagnostic(result.Error ?? "execution failed", 300)
    };

    private static string Output(ExecTool.ExecResult result)
    {
        var output = result.Stdout.TrimEnd('\n');
        if (result.Stderr.Length > 0)
            output += (output.Length == 0 ? string.Empty : "\n") + "[stderr]\n" + result.Stderr.TrimEnd('\n');
        var cut = result.StdoutTruncated || result.StderrTruncated;
        if (output.Length > MaximumOutputCharacters)
        {
            output = TextBounds.Truncate(output, MaximumOutputCharacters);
            cut = true;
        }
        return cut
            ? output + $"\n[output cut to {MaximumOutputCharacters} characters; stdout {result.StdoutByteCount} bytes, stderr {result.StderrByteCount} bytes in total]"
            : output;
    }
}

// Expands a template into the user's turn: validates agent/model targets, waits for
// no contention, runs interpolation and substitutes arguments.
internal sealed class CommandTemplateExpander(
    IConfiguration configuration,
    CommandExecutionRoots roots,
    CommandInterpolationRunner runner,
    ProviderAdapterCatalog providerAdapters,
    ConversationTurnAdmissionService turnAdmission)
{
    internal const int MaximumExpandedCharacters = 60_000;

    private readonly string _connectionString = configuration.GetConnectionString("Postgres")
        ?? throw new InvalidOperationException("Required configuration 'ConnectionStrings:Postgres' is missing or empty.");

    internal async Task<CommandResult> ExpandAsync(
        CommandTemplate template, CommandInvocation invocation, CancellationToken cancellationToken)
    {
        var route = invocation.RequiredRoute;
        var label = "/" + template.Name;
        var segments = CommandTemplateText.Parse(template.Body, out var syntax);
        if (syntax is not null)
            return CommandResult.Failed("command_template_invalid", $"{label} cannot run: {syntax}");

        Guid? separateAgent = null;
        if (template.Agent is { } agentName)
        {
            var agents = await FindAgentsAsync(route.OwnerUserId, agentName, cancellationToken);
            if (agents.Count != 1)
                return CommandResult.Failed("command_agent_unavailable", agents.Count == 0
                    ? $"{label} runs as agent \"{agentName}\", which does not exist."
                    : $"{label} runs as agent \"{agentName}\", which matches {agents.Count} agents; name a unique agent or its ID.");
            if (agents[0] != route.AgentId) separateAgent = agents[0];
        }
        if (template.Subagent) separateAgent ??= route.AgentId;
        if (separateAgent is not null && invocation.Surface == CommandSurface.Channel)
            return CommandResult.Failed("command_separate_conversation_unavailable",
                $"{label} runs in a separate conversation (subagent or another agent), which a channel binding cannot show. Run it from the Harness web app.");

        CommandModelSelection? selection = null;
        if (template.Model is { } model && (separateAgent is not null || model != route.SelectedModel))
        {
            if (!route.Provider.Enabled)
                return CommandResult.Failed("command_model_unavailable",
                    $"{label} selects model \"{model}\", but the provider \"{route.Provider.Name}\" is disabled.");
            IReadOnlyList<ProviderModel> models;
            try { models = await providerAdapters.ListModelsAsync(route.Provider with { Model = model }, cancellationToken); }
            catch (Exception exception) when (ProviderCapabilityFailures.IsExpected(exception, cancellationToken))
            {
                return CommandResult.Failed("command_model_unavailable",
                    $"{label} selects model \"{model}\", but the provider model catalog is temporarily unavailable.");
            }
            if (!models.Any(item => string.Equals(item.Id, model, StringComparison.Ordinal)))
                return CommandResult.Failed("command_model_unavailable",
                    $"{label} selects model \"{model}\", which the provider \"{route.Provider.Name}\" does not list.");
            selection = new(route.Provider.Id, route.SelectedModel, route.ReasoningEffort, model);
        }

        var commands = segments.OfType<CommandTemplateText.Interpolation>().Select(item => item.Command).ToArray();
        var tokens = CommandArguments.Split(invocation.Arguments);
        var records = new Queue<CommandInterpolationRecord>();
        if (commands.Length > 0)
        {
            // Interpolation has effects and costs time; do not run it for a turn that
            // admission would only refuse or defer. Admission still decides. A separate-
            // conversation template is checked too: its commands run in this conversation's
            // execution root, which must not be shared with an active run.
            if (await turnAdmission.PreflightContentionAsync(route.OwnerUserId, route.ConversationId, cancellationToken)
                    is { } contention)
                return new(CommandStatus.Failed, "command_conversation_busy",
                    "The conversation is busy; the command will run when it is free.", Contention: contention);
            var root = await roots.ResolveAsync(route, cancellationToken);
            var outcome = await runner.RunAsync(route, root, template, commands, tokens, invocation.Arguments, cancellationToken);
            if (outcome.DeniedReason is not null)
                return CommandResult.Failed("command_interpolation_denied", $"{label} was not run: {outcome.DeniedReason}");
            if (outcome.Failure is not null)
                return CommandResult.Failed("command_interpolation_failed", $"{label} failed: {outcome.Failure}");
            foreach (var record in outcome.Records) records.Enqueue(record);
        }

        var highest = segments.OfType<CommandTemplateText.Placeholder>().Select(item => item.Index).DefaultIfEmpty(0).Max();
        var builder = new StringBuilder();
        foreach (var segment in segments)
        {
            switch (segment)
            {
                case CommandTemplateText.Literal literal:
                    builder.Append(literal.Text);
                    break;
                case CommandTemplateText.Placeholder { Index: 0 }:
                    builder.Append(invocation.Arguments);
                    break;
                case CommandTemplateText.Placeholder placeholder:
                    var position = placeholder.Index - 1;
                    if (position < tokens.Count)
                        builder.Append(placeholder.Index == highest
                            ? string.Join(' ', tokens.Skip(position))
                            : tokens[position]);
                    break;
                case CommandTemplateText.Interpolation:
                    AppendRecord(builder, records.Dequeue());
                    break;
            }
        }
        var body = builder.ToString().Trim();
        if (!segments.OfType<CommandTemplateText.Placeholder>().Any() && invocation.Arguments is not null)
            body += "\n\n" + invocation.Arguments;
        var content = CommandTurnText.Compose(template.Name, template.Path ?? "global template", body);
        if (content.Length > MaximumExpandedCharacters)
            return CommandResult.Failed("command_expansion_too_large",
                $"{label} expands to {content.Length} characters; the limit is {MaximumExpandedCharacters}. Shorten the template or its command output.");
        return CommandResult.TurnRequested(new(content, selection, separateAgent,
            separateAgent is null ? null : TextBounds.Truncate(
                (label + (invocation.Arguments is null ? string.Empty : " " + invocation.Arguments)).ReplaceLineEndings(" "), 200)));
    }

    private static void AppendRecord(StringBuilder builder, CommandInterpolationRecord record)
    {
        // A record starts its own line; text before it on that line keeps no trailing blanks.
        while (builder.Length > 0 && builder[^1] is ' ' or '\t') builder.Length--;
        if (builder.Length > 0 && builder[^1] != '\n') builder.Append('\n');
        builder.Append("[Harness command output: `").Append(record.Command).Append("` · ").Append(record.Status).Append("]\n");
        if (record.Output.Length > 0) builder.Append(record.Output).Append('\n');
        builder.Append("[/Harness command output]\n");
    }

    private async Task<IReadOnlyList<Guid>> FindAgentsAsync(Guid ownerUserId, string agent, CancellationToken cancellationToken)
    {
        await using var ownerDb = await OwnerDb.ScopeAsync(_connectionString, ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT id FROM agents
            WHERE owner_user_id=@owner AND (name=@agent OR id::text=lower(@agent))
            ORDER BY id LIMIT 5;
            """, connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        command.Parameters.AddWithValue("agent", agent);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetGuid(0));
        return ids;
    }
}

internal static class CommandTurnText
{
    // The first line of every command-produced turn names the command and its source,
    // so the transcript and the model can tell a command's prompt from typed text.
    internal static string Compose(string name, string source, string body) =>
        $"{Opening}{name} · {source}]\n{body}";

    private const string Opening = "[Harness command /";

    /// <summary>The command that a turn's text came from, as "/name"; null for typed text.</summary>
    internal static string? Command(string text) => text.StartsWith(Opening, StringComparison.Ordinal) && text.IndexOf(" · ", StringComparison.Ordinal) is > 0 and var end
        ? text[(Opening.Length - 1)..end] : null;
}
