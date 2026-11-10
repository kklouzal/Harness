using System.Text.Json.Nodes;

/// <summary>Who makes a tool call and where it runs.</summary>
/// <param name="WorkspaceRoot">The execution root on the server (agent workspace, or a coding worktree).</param>
/// <param name="ProjectId">The coding project, when the conversation codes in one; selects project-scope rules
/// and the root's versioned <c>.harness/rules</c> file.</param>
/// <param name="Mode">The coding mode the call runs in (fixed for a run; always Build for agent roots).</param>
/// <param name="DisabledTools">Tools switched off for the run, as claimed: its channel binding's switches, plus the memory retrieval tools in a multi-user conversation (MultiUserMemoryLookups).</param>
internal sealed record ToolPolicySubject(
    Guid OwnerUserId,
    Guid AgentId,
    Guid ConversationId,
    string WorkspaceRoot,
    Guid? ProjectId = null,
    CodingMode Mode = CodingMode.Build,
    IReadOnlySet<string>? DisabledTools = null,
    // A subagent member's run (it has no ask_user: it asks its parent).
    bool Member = false);

/// <summary>A path a tool call reads or writes, as the model supplied it.</summary>
internal sealed record ToolPathAccess(string Path, PathAccess Access);

/// <summary>What an accepted tool call would do, described for policies before it executes.</summary>
/// <param name="ShellCommand">Shell text the call runs: <c>exec</c> commands and <c>exec_interactive</c> start commands.</param>
/// <param name="Device">The device label when the call targets a device; null on Harness (companion specification 17.3).</param>
/// <param name="RemoteEffect">The call runs commands on another system with effects Harness cannot know (ssh run).</param>
internal sealed record ToolPolicyOperation(string ToolName, string? ShellCommand, IReadOnlyList<ToolPathAccess> Paths,
    McpToolPolicyFacts? Mcp = null, string? Device = null, bool RemoteEffect = false);

/// <summary>An MCP call's identity and its owner-set read-only flag (docs/mcp.md#policies).</summary>
internal sealed record McpToolPolicyFacts(string ServerName, string ToolName, bool ReadOnly);

/// <summary>A refused call: <paramref name="Error"/> is the bounded audit error, <paramref name="Content"/> the model-facing receipt.</summary>
internal sealed record ToolPolicyRefusal(string Policy, string Error, string Content);

/// <param name="HiddenPath">For the file tools: workspace-relative paths the call must not reveal (listing and
/// search entries, <c>file_read</c> suggestions, nested project-instruction files).</param>
internal sealed record ToolPolicyDecision(ToolPolicyRefusal? Refusal, Func<string, bool>? HiddenPath = null)
{
    internal static readonly ToolPolicyDecision Allowed = new(Refusal: null);
}

/// <summary>
/// A check applied to every accepted tool call at dispatch, before it executes
/// (RunWorker.ExecuteAcceptedToolAsync). Deny rules implement it; plan mode adds another
/// implementation. A policy must not execute anything and must fail closed.
/// </summary>
internal interface IToolCallPolicy
{
    string Name { get; }
    ValueTask<ToolPolicyDecision> EvaluateAsync(ToolPolicySubject subject, ToolPolicyOperation operation,
        CancellationToken cancellationToken);
}

/// <summary>Applies every registered policy in order; the first refusal wins and hidden-path filters combine.</summary>
internal sealed class ToolCallPolicyChain(IEnumerable<IToolCallPolicy> policies, ILogger<ToolCallPolicyChain>? logger = null)
{
    private readonly IToolCallPolicy[] _policies = policies.ToArray();

    internal async ValueTask<ToolPolicyDecision> EvaluateAsync(ToolPolicySubject subject, ToolPolicyOperation operation,
        CancellationToken cancellationToken)
    {
        Func<string, bool>? hidden = null;
        foreach (var policy in _policies)
        {
            ToolPolicyDecision decision;
            try
            {
                decision = await policy.EvaluateAsync(subject, operation, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (logger?.IsEnabled(LogLevel.Warning) == true)
                    logger.LogWarning(exception, "Tool policy {Policy} failed for {Tool} in conversation {ConversationId}; the call is refused",
                        policy.Name, operation.ToolName, subject.ConversationId);
                const string error = "The tool call was not run because its rules could not be evaluated. Retry once; if it fails again, tell the user that rule evaluation is failing.";
                return new(new(policy.Name, error, ModelInputJson.Serialize(new { status = "refused", error, policy = policy.Name })));
            }
            if (decision.Refusal is not null) return decision;
            if (decision.HiddenPath is { } next)
            {
                var previous = hidden;
                hidden = previous is null ? next : path => previous(path) || next(path);
            }
        }
        return hidden is null ? ToolPolicyDecision.Allowed : new(null, hidden);
    }
}

/// <summary>Removes entries hidden by a policy from listing and search results.</summary>
internal static class ToolPolicyResultFilter
{
    internal static FileTools.ListFileResult Apply(FileTools.ListFileResult result, Func<string, bool>? hidden)
    {
        if (hidden is null || result.Entries.Count == 0) return result;
        var entries = result.Entries.Where(entry => !hidden(entry.Path)).ToArray();
        return entries.Length == result.Entries.Count ? result : result with
        {
            Entries = entries,
            Note = Combine(result.Note, $"{result.Entries.Count - entries.Length} entries are hidden by read deny rules.")
        };
    }

    internal static FileTools.SearchFileResult Apply(FileTools.SearchFileResult result, Func<string, bool>? hidden)
    {
        if (hidden is null || result.Matches.Count == 0) return result;
        var matches = result.Matches.Where(match => !hidden(match.Path)).ToArray();
        return matches.Length == result.Matches.Count ? result : result with
        {
            Matches = matches,
            Note = Combine(result.Note, $"{result.Matches.Count - matches.Length} matches in files hidden by read deny rules were removed.")
        };
    }

    private static string Combine(string? note, string addition) => note is null ? addition : note + " " + addition;
}

/// <summary>Deny rules (Settings → Rules and the project's <c>.harness/rules</c>) as a dispatch policy.</summary>
internal sealed class DenyRuleToolPolicy(DenyRuleStore store, BashParserLibrary parser) : IToolCallPolicy
{
    private const int MaxReportedDenials = 5;

    public string Name => "deny_rules";

    public async ValueTask<ToolPolicyDecision> EvaluateAsync(ToolPolicySubject subject, ToolPolicyOperation operation,
        CancellationToken cancellationToken)
    {
        var rules = await LoadRuleSetAsync(store, subject.OwnerUserId, subject.AgentId, subject.ProjectId,
            subject.ProjectId is null ? null : subject.WorkspaceRoot, cancellationToken);
        // Shell and path rules are Harness-only: they parse Bash and are workspace-relative, and have no
        // meaning on a device, where only tool rules apply (docs/execution.md#nodes). The operation
        // of a device target carries no shell text, and paths only for a node_copy's Harness side.
        var evaluation = Evaluate(rules, subject.WorkspaceRoot, operation);
        if (evaluation.Denials.Count > 0) return new(Refusal(Name, evaluation.Denials));
        if (operation.Device is not null) return ToolPolicyDecision.Allowed;
        if (operation.ToolName is FileTools.ListName or FileTools.SearchName or FileTools.ReadName or FileTools.EditName
                or FileTools.CreateName && HasReadPathDenies(rules))
            return new(null, path => DenyRuleEvaluator.Evaluate(rules, new(null, null, [(path, PathAccess.Read)]),
                () => throw new InvalidOperationException("Path checks do not analyse shell text."), null).Denials.Count > 0);
        return ToolPolicyDecision.Allowed;
    }

    internal DenyRuleEvaluation Evaluate(DenyRuleSet rules, string? workspaceRoot, ToolPolicyOperation operation)
    {
        var paths = new List<(string, PathAccess)>();
        foreach (var access in operation.Paths)
        {
            if (workspaceRoot is null) break;
            if (DenyRuleEvaluator.NormalizeToolPath(access.Path, workspaceRoot) is { } normalized)
                paths.Add((normalized, access.Access));
        }
        var root = workspaceRoot is null ? null
            : new ShellPathRoot(WorkspacePathNormalization.ExecVisibleRoot(workspaceRoot), workspaceRoot);
        return DenyRuleEvaluator.Evaluate(rules, new(operation.ToolName, operation.ShellCommand, paths),
            () => new BashCommandAnalyzer(parser.Parser, parser.Diagnostic,
                workspaceRoot is null ? null : new WorkspaceShellScriptReader(workspaceRoot, root), root), root);
    }

    private static bool HasReadPathDenies(DenyRuleSet rules) => rules.Scopes().Any(scope => scope.Rules.Any(rule =>
        rule.Rule is { Kind: DenyRuleKind.Path, Effect: DenyRuleEffect.Deny } && (rule.Rule.Access!.Value & PathAccess.Read) != 0));

    /// <summary>Loads Settings rules and, for a project root, its <c>.harness/rules</c> file.</summary>
    internal static async Task<DenyRuleSet> LoadRuleSetAsync(DenyRuleStore store, Guid ownerUserId, Guid? agentId,
        Guid? projectId, string? projectRoot, CancellationToken cancellationToken)
    {
        var stored = await store.LoadApplicableAsync(ownerUserId, agentId, projectId, cancellationToken);
        IReadOnlyList<DenyRule>? fileRules = null;
        string? fileError = null;
        if (projectId is not null && projectRoot is not null)
            fileRules = ReadProjectRulesFile(projectRoot, projectId.Value, out fileError);
        return DenyRuleSet.Create(stored, fileRules, fileError);
    }

    /// <summary>
    /// The root's <c>.harness/rules</c>: null rules without error when absent. The file is
    /// opened like a file-tool read (openat2 beneath the root, no symbolic link in any
    /// component, regular files only), so a link, inside or outside the root, fails closed.
    /// </summary>
    internal static IReadOnlyList<DenyRule>? ReadProjectRulesFile(string projectRoot, Guid projectId, out string? error)
    {
        error = null;
        byte[] content;
        try
        {
            using var stream = WorkspaceFileSystem.OpenFileForRead(ProjectRulesFile.RelativePath, projectRoot);
            var buffer = new byte[ProjectRulesFile.MaxBytes + 1];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0)
                total += read;
            if (total > ProjectRulesFile.MaxBytes)
            {
                error = $"{ProjectRulesFile.RelativePath} exceeds {ProjectRulesFile.MaxBytes / 1024} KiB.";
                return null;
            }
            content = buffer[..total];
        }
        catch (IOException exception) when (WorkspaceFileSystem.IsMissingPath(exception))
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = $"{ProjectRulesFile.RelativePath} could not be read ({TextBounds.BoundDiagnostic(exception.Message, 200)}); " +
                    "it must be a regular file, not a symbolic link.";
            return null;
        }
        return ProjectRulesFile.Parse(content, projectId, out error);
    }

    internal static ToolPolicyRefusal Refusal(string policy, IReadOnlyList<DenyRuleDenial> denials)
    {
        var first = denials[0];
        var error = TextBounds.BoundDiagnostic($"Refused by deny rules; nothing was run. {first.Reason} {first.Suggestion}", 1000);
        var listed = new JsonArray();
        foreach (var denial in denials.Take(MaxReportedDenials))
        {
            var entry = new JsonObject
            {
                ["subject"] = TextBounds.BoundDiagnostic(denial.Subject, 300),
                ["construct"] = denial.Construct,
                ["reason"] = TextBounds.BoundDiagnostic(denial.Reason, 1000),
                ["suggestion"] = denial.Suggestion,
            };
            if (denial.Uncertain) entry["uncertain"] = true;
            if (denial.Rule is { } rule)
                entry["rule"] = new JsonObject
                {
                    ["scope"] = DenyRuleNames.Scope(rule.Scope),
                    ["kind"] = DenyRuleNames.Kind(rule.Kind),
                    ["pattern"] = rule.Pattern,
                    ["access"] = DenyRuleNames.Access(rule.Access),
                    ["note"] = rule.Note.Length == 0 ? null : TextBounds.BoundDiagnostic(rule.Note, 300),
                    ["source"] = rule.Source == DenyRuleSource.ProjectFile ? ProjectRulesFile.RelativePath : "settings",
                };
            listed.Add(entry);
        }
        var payload = new JsonObject
        {
            ["status"] = "refused",
            ["policy"] = policy,
            ["error"] = error,
            ["denials"] = listed,
        };
        if (denials.Count > MaxReportedDenials) payload["more_denials"] = denials.Count - MaxReportedDenials;
        payload["note"] = "Rules are set by the user in Settings → Rules (and a project's .harness/rules). Do not try to evade them with other spellings, wrappers or scripts.";
        return new(policy, error, payload.ToJsonString(ModelInputJson.Options));
    }
}
