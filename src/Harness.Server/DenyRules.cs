using System.Text;
using System.Text.Json;

internal enum DenyRuleScope
{
    Global,
    Project,
    Agent,
}

internal enum DenyRuleKind
{
    Tool,
    Shell,
    Path,
    /// <summary>Reserved; refused at creation until network rules are enforced.</summary>
    Network,
}

internal enum DenyRuleEffect
{
    Deny,
    Allow,
    /// <summary>Reserved for later approvals; refused at creation.</summary>
    Ask,
}

/// <summary>Where a rule came from: the rules table, or the project's versioned <c>.harness/rules</c>.</summary>
internal enum DenyRuleSource
{
    Settings,
    ProjectFile,
}

internal sealed record DenyRule(
    Guid Id,
    DenyRuleScope Scope,
    Guid? ProjectId,
    Guid? AgentId,
    DenyRuleKind Kind,
    DenyRuleEffect Effect,
    PathAccess? Access,
    string Pattern,
    string Note,
    bool Enabled,
    int Position,
    string? DefaultKey,
    long Revision,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DenyRuleSource Source = DenyRuleSource.Settings);

/// <summary>The user-editable content of a rule, validated identically for the API and the rules file.</summary>
internal sealed record DenyRuleDefinition(DenyRuleKind Kind, DenyRuleEffect Effect, PathAccess? Access, string Pattern, string Note);

internal sealed record CompiledDenyRule(DenyRule Rule, ShellCommandPattern? Shell, PathRulePattern? Path);

internal static class DenyRuleNames
{
    internal static string Scope(DenyRuleScope value) => value switch
    {
        DenyRuleScope.Global => "global",
        DenyRuleScope.Project => "project",
        _ => "agent"
    };

    internal static string Kind(DenyRuleKind value) => value switch
    {
        DenyRuleKind.Tool => "tool",
        DenyRuleKind.Shell => "shell",
        DenyRuleKind.Path => "path",
        _ => "network"
    };

    internal static string Effect(DenyRuleEffect value) => value switch
    {
        DenyRuleEffect.Deny => "deny",
        DenyRuleEffect.Allow => "allow",
        _ => "ask"
    };

    internal static string? Access(PathAccess? value) => value switch
    {
        null => null,
        PathAccess.Read => "read",
        PathAccess.Write => "write",
        _ => "read_write"
    };

    internal static DenyRuleScope? ParseScope(string? value) => value switch
    {
        "global" => DenyRuleScope.Global,
        "project" => DenyRuleScope.Project,
        "agent" => DenyRuleScope.Agent,
        _ => null
    };

    internal static DenyRuleKind? ParseKind(string? value) => value switch
    {
        "tool" => DenyRuleKind.Tool,
        "shell" => DenyRuleKind.Shell,
        "path" => DenyRuleKind.Path,
        "network" => DenyRuleKind.Network,
        _ => null
    };

    internal static DenyRuleEffect? ParseEffect(string? value) => value switch
    {
        "deny" => DenyRuleEffect.Deny,
        "allow" => DenyRuleEffect.Allow,
        "ask" => DenyRuleEffect.Ask,
        _ => null
    };

    internal static PathAccess? ParseAccess(string? value) => value switch
    {
        "read" => PathAccess.Read,
        "write" => PathAccess.Write,
        "read_write" => PathAccess.ReadWrite,
        _ => null
    };
}

internal static class DenyRuleValidation
{
    internal const int MaxPatternLength = 1000;
    internal const int MaxNoteLength = 2000;

    internal static IReadOnlySet<string> KnownToolNames { get; } = new HashSet<string>(
        HarnessToolCatalog.All.Select(tool => tool.Name).Append(SubagentTools.TeamName)
            .Concat(CloakTools.Definitions.Concat(CloakTools.VoiceDefinitions).Select(tool => tool.Name)),
        StringComparer.Ordinal);

    /// <summary>Validates text fields from a request or rules file into a definition.</summary>
    internal static DenyRuleDefinition? Validate(string? kind, string? effect, string? access, string? pattern,
        string? note, out string? error)
    {
        error = null;
        var parsedKind = DenyRuleNames.ParseKind(kind);
        if (parsedKind is null)
        {
            error = "Kind must be 'tool', 'shell' or 'path'.";
            return null;
        }
        if (parsedKind == DenyRuleKind.Network)
        {
            error = "Network rules are reserved and not enforced yet; they cannot be created.";
            return null;
        }
        var parsedEffect = DenyRuleNames.ParseEffect(effect);
        if (parsedEffect is null)
        {
            error = "Effect must be 'deny' or 'allow'.";
            return null;
        }
        if (parsedEffect == DenyRuleEffect.Ask)
        {
            error = "The 'ask' effect is reserved for later approvals and cannot be used yet; use 'deny' or 'allow'.";
            return null;
        }
        PathAccess? parsedAccess = null;
        if (parsedKind == DenyRuleKind.Path)
        {
            parsedAccess = DenyRuleNames.ParseAccess(access);
            if (parsedAccess is null)
            {
                error = "Path rules need access 'read', 'write' or 'read_write'.";
                return null;
            }
        }
        else if (access is not null)
        {
            error = "Only path rules take an access value.";
            return null;
        }
        note ??= "";
        if (!TextBounds.IsPersistable(note) || note.Length > MaxNoteLength)
        {
            error = $"Note must be valid text of at most {MaxNoteLength} characters.";
            return null;
        }
        if (string.IsNullOrWhiteSpace(pattern) || !TextBounds.IsPersistable(pattern)
            || pattern.Length > MaxPatternLength || pattern != pattern.Trim() || pattern.Contains('\n') || pattern.Contains('\r'))
        {
            error = $"Pattern must be one line of 1 to {MaxPatternLength} characters without surrounding whitespace.";
            return null;
        }
        var definition = new DenyRuleDefinition(parsedKind.Value, parsedEffect.Value, parsedAccess, pattern, note);
        return Compile(definition, out error) is null ? null : definition;
    }

    internal static (ShellCommandPattern? Shell, PathRulePattern? Path)? Compile(DenyRuleDefinition definition, out string? error)
    {
        error = null;
        switch (definition.Kind)
        {
            case DenyRuleKind.Tool:
                // MCP tools are dynamic (servers add and rename them), so their rules are checked by
                // form: '<server>__<tool>' where '*' matches any characters (docs/mcp.md#policies).
                if (!KnownToolNames.Contains(definition.Pattern) && !McpToolNaming.ValidRulePattern(definition.Pattern))
                {
                    error = $"Tool rules name one Harness tool exactly, or MCP tools as '<server>__<tool>' where '*' matches any characters (for example 'github__*'); '{TextBounds.BoundDiagnostic(definition.Pattern, 80)}' is neither. Known tools: {string.Join(", ", KnownToolNames.Order(StringComparer.Ordinal))}.";
                    return null;
                }
                return (null, null);
            case DenyRuleKind.Shell:
                var shell = ShellCommandPattern.TryParse(definition.Pattern, out error);
                return shell is null ? null : (shell, null);
            case DenyRuleKind.Path:
                var path = PathRulePattern.TryParse(definition.Pattern, out error);
                return path is null ? null : (null, path);
            default:
                error = "Network rules are not enforced.";
                return null;
        }
    }

    internal static CompiledDenyRule? CompileRule(DenyRule rule)
    {
        var compiled = Compile(new(rule.Kind, rule.Effect, rule.Access, rule.Pattern, rule.Note), out _);
        return compiled is null ? null : new(rule, compiled.Value.Shell, compiled.Value.Path);
    }
}

/// <summary>
/// The versioned project rules file, <c>.harness/rules</c> at the project root:
/// <code>{"version":1,"rules":[{"effect":"deny","kind":"shell","pattern":"git push *","note":"..."},
/// {"effect":"deny","kind":"path","access":"read","pattern":"secrets/**"}]}</code>
/// Parsing is strict: no comments, trailing commas, duplicate or unknown properties.
/// </summary>
internal static class ProjectRulesFile
{
    internal const string RelativePath = ".harness/rules";
    internal const int MaxBytes = 64 * 1024;
    internal const int MaxRules = 256;

    internal static IReadOnlyList<DenyRule>? Parse(byte[] content, Guid? projectId, out string? error)
    {
        error = null;
        if (content.Length > MaxBytes)
        {
            error = $"{RelativePath} exceeds {MaxBytes / 1024} KiB.";
            return null;
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content, new JsonDocumentOptions
            {
                MaxDepth = 8,
                AllowDuplicateProperties = false,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false
            });
        }
        catch (JsonException exception)
        {
            error = $"{RelativePath} is not valid JSON: {TextBounds.BoundDiagnostic(exception.Message, 200)}";
            return null;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = $"{RelativePath} must be a JSON object {{\"version\":1,\"rules\":[...]}}.";
                return null;
            }
            if (!OnlyProperties(root, ["version", "rules"], "the top level", out error)) return null;
            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var number) || number != 1)
            {
                error = $"{RelativePath} needs \"version\": 1.";
                return null;
            }
            if (!root.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            {
                error = $"{RelativePath} needs a \"rules\" array.";
                return null;
            }
            if (rules.GetArrayLength() > MaxRules)
            {
                error = $"{RelativePath} has more than {MaxRules} rules.";
                return null;
            }
            var parsed = new List<DenyRule>();
            var index = 0;
            foreach (var rule in rules.EnumerateArray())
            {
                index++;
                if (rule.ValueKind != JsonValueKind.Object)
                {
                    error = $"{RelativePath} rule {index} must be an object.";
                    return null;
                }
                if (!OnlyProperties(rule, ["effect", "kind", "access", "pattern", "note"], $"rule {index}", out error)) return null;
                string? Text(string name, out bool invalid)
                {
                    invalid = false;
                    if (!rule.TryGetProperty(name, out var value)) return null;
                    if (value.ValueKind == JsonValueKind.String) return value.GetString();
                    invalid = true;
                    return null;
                }
                var effect = Text("effect", out var badEffect);
                var kind = Text("kind", out var badKind);
                var access = Text("access", out var badAccess);
                var pattern = Text("pattern", out var badPattern);
                var note = Text("note", out var badNote);
                if (badEffect || badKind || badAccess || badPattern || badNote)
                {
                    error = $"{RelativePath} rule {index}: every field must be a string.";
                    return null;
                }
                var definition = DenyRuleValidation.Validate(kind, effect, access, pattern, note, out var ruleError);
                if (definition is null)
                {
                    error = $"{RelativePath} rule {index}: {ruleError}";
                    return null;
                }
                parsed.Add(new(Guid.Empty, DenyRuleScope.Project, projectId, null, definition.Kind, definition.Effect,
                    definition.Access, definition.Pattern, definition.Note, true, index, null, 0,
                    DateTime.MinValue, DateTime.MinValue, DenyRuleSource.ProjectFile));
            }
            return parsed;
        }
    }

    private static bool OnlyProperties(JsonElement element, string[] allowed, string where, out string? error)
    {
        error = null;
        foreach (var property in element.EnumerateObject())
        {
            if (allowed.Contains(property.Name, StringComparer.Ordinal)) continue;
            error = $"{RelativePath} has an unknown property '{TextBounds.BoundDiagnostic(property.Name, 60)}' in {where}; allowed: {string.Join(", ", allowed)}.";
            return false;
        }
        return true;
    }
}

/// <summary>The enabled rules that apply to one conversation, ordered within each scope.</summary>
internal sealed class DenyRuleSet
{
    internal static readonly DenyRuleSet Empty = new([], [], [], null);

    internal DenyRuleSet(IReadOnlyList<CompiledDenyRule> global, IReadOnlyList<CompiledDenyRule> project,
        IReadOnlyList<CompiledDenyRule> agent, string? projectFileError)
    {
        Global = global;
        Project = project;
        Agent = agent;
        ProjectFileError = projectFileError;
    }

    internal IReadOnlyList<CompiledDenyRule> Global { get; }
    /// <summary>Project rules: the rules file first, then the Settings rules (which therefore win ties).</summary>
    internal IReadOnlyList<CompiledDenyRule> Project { get; }
    internal IReadOnlyList<CompiledDenyRule> Agent { get; }
    /// <summary>Set when the project's rules file exists but is invalid; the project scope then fails closed.</summary>
    internal string? ProjectFileError { get; }

    internal IEnumerable<(DenyRuleScope Scope, IReadOnlyList<CompiledDenyRule> Rules)> Scopes()
    {
        yield return (DenyRuleScope.Global, Global);
        yield return (DenyRuleScope.Project, Project);
        yield return (DenyRuleScope.Agent, Agent);
    }

    /// <summary>
    /// Shell text is parsed only when an enabled deny rule could be affected by it:
    /// a shell rule, a path rule (redirect targets and file operands), or an invalid
    /// project rules file.
    /// </summary>
    internal bool RequiresShellAnalysis => ProjectFileError is not null || Scopes().Any(scope =>
        scope.Rules.Any(rule => rule.Rule.Effect == DenyRuleEffect.Deny && rule.Rule.Kind is DenyRuleKind.Shell or DenyRuleKind.Path));

    internal static DenyRuleSet Create(IEnumerable<DenyRule> settingsRules, IReadOnlyList<DenyRule>? fileRules, string? projectFileError)
    {
        var global = new List<CompiledDenyRule>();
        var project = new List<CompiledDenyRule>();
        var agent = new List<CompiledDenyRule>();
        foreach (var rule in fileRules ?? [])
            if (DenyRuleValidation.CompileRule(rule) is { } compiled) project.Add(compiled);
        foreach (var rule in settingsRules.Where(rule => rule.Enabled)
                     .OrderBy(rule => rule.Position).ThenBy(rule => rule.CreatedAt).ThenBy(rule => rule.Id))
        {
            // Stored rules were validated on write; a pattern that no longer compiles
            // (for example a removed tool) cannot match and is reported by the API.
            if (DenyRuleValidation.CompileRule(rule) is not { } compiled) continue;
            (rule.Scope switch
            {
                DenyRuleScope.Global => global,
                DenyRuleScope.Project => project,
                _ => agent
            }).Add(compiled);
        }
        return new(global, project, agent, projectFileError);
    }
}

/// <summary>What one tool call does that rules can restrict.</summary>
/// <param name="Paths">Root-relative normalized paths (see <see cref="DenyRuleEvaluator.NormalizeToolPath"/>).</param>
internal sealed record DenyRuleRequest(string? ToolName, string? ShellCommand, IReadOnlyList<(string Path, PathAccess Access)> Paths);

internal sealed record DenyRuleMatch(string SubjectKind, string Subject, DenyRuleScope Scope, DenyRule Rule, PatternMatch Match);

internal sealed record DenyRuleDenial(
    string SubjectKind,
    string Subject,
    string Construct,
    string Reason,
    string Suggestion,
    DenyRuleScope? Scope,
    DenyRule? Rule,
    bool Uncertain);

internal sealed record DenyRuleEvaluation(
    IReadOnlyList<DenyRuleDenial> Denials,
    IReadOnlyList<DenyRuleMatch> Matches,
    BashAnalysis? Analysis);

/// <summary>
/// Evaluates a tool call against a <see cref="DenyRuleSet"/>. Within a scope, the last
/// matching rule (by position) decides; across scopes a deny always wins, so a more
/// specific scope cannot lift a broader deny. Scope precedence global &lt; project &lt;
/// agent orders the reported denials (most specific first). A possible match (run-time
/// values or unexpanded globs) counts for deny rules but never for allow rules.
/// </summary>
internal static class DenyRuleEvaluator
{
    private static readonly DenyRuleScope[] ReportOrder = [DenyRuleScope.Agent, DenyRuleScope.Project, DenyRuleScope.Global];

    internal static DenyRuleEvaluation Evaluate(DenyRuleSet rules, DenyRuleRequest request,
        Func<BashCommandAnalyzer> analyzer, ShellPathRoot? shellRoot)
    {
        var denials = new List<DenyRuleDenial>();
        var matches = new List<DenyRuleMatch>();
        BashAnalysis? analysis = null;

        if (rules.ProjectFileError is { } fileError
            && !(request.ShellCommand is null && request.Paths.Count > 0
                 && request.Paths.All(path => path.Path == ProjectRulesFile.RelativePath)))
            denials.Add(new("rules", ProjectRulesFile.RelativePath, "invalid project rules file", fileError,
                $"Fix {ProjectRulesFile.RelativePath} (file_read, file_edit and file_create may still open it), or ask the user to correct it. Until it is valid, project-scope rules fail closed.",
                DenyRuleScope.Project, null, false));

        if (request.ToolName is { } tool)
            Decide(rules, DenyRuleKind.Tool, null, "tool", tool, "tool",
                rule => McpToolNaming.RuleMatches(rule.Rule.Pattern, tool)
                    // playwright_page was the one browser tool when rules naming it were written; the
                    // three tools share its session (run_code can still navigate), so the rule keeps
                    // covering all of them.
                    || rule.Rule.Pattern == PlaywrightPageTool.Name && PlaywrightPageTool.IsTool(tool)
                    ? PatternMatch.Definite : PatternMatch.None, denials, matches,
                $"Use another tool, or ask the user to change the rule in Settings → Rules.");

        if (request.ShellCommand is { } command && rules.RequiresShellAnalysis)
        {
            analysis = analyzer().Analyze(command);
            foreach (var invocation in analysis.Commands)
            {
                var display = invocation.Display;
                Decide(rules, DenyRuleKind.Shell, null, "command", display, invocation.Origin,
                    rule => rule.Shell!.Match(invocation.Argv), denials, matches,
                    "Do not work around the rule with another spelling, wrapper or script; use a different approach or ask the user.");
            }
            foreach (var access in analysis.Paths)
            {
                if (ShellPathElements(access.Path, shellRoot) is not { } elements) continue;
                Decide(rules, DenyRuleKind.Path, access.Access, "path", access.Path.Source, $"{access.Construct} in {access.Origin}",
                    rule => rule.Path!.Match(elements), denials, matches,
                    "Choose a path the rules allow, or ask the user.");
            }
            foreach (var opaque in analysis.Opaque)
                denials.Add(new("command", opaque.Source, opaque.Construct,
                    $"The command contains {opaque.Construct} ({opaque.Origin}), so the commands it would run cannot be checked against the shell and path rules that apply here.",
                    opaque.Suggestion, null, null, false));
        }

        foreach (var (path, access) in request.Paths)
            Decide(rules, DenyRuleKind.Path, access, "path", path, "file tool",
                rule => rule.Path!.Matches(path) ? PatternMatch.Definite : PatternMatch.None, denials, matches,
                "Choose a path the rules allow, or ask the user.");

        return new(denials, matches, analysis);
    }

    private static void Decide(DenyRuleSet rules, DenyRuleKind kind, PathAccess? access, string subjectKind,
        string subject, string construct, Func<CompiledDenyRule, PatternMatch> match,
        List<DenyRuleDenial> denials, List<DenyRuleMatch> matches, string suggestion)
    {
        var verdicts = new Dictionary<DenyRuleScope, (CompiledDenyRule Rule, PatternMatch Match)>();
        foreach (var (scope, scopeRules) in rules.Scopes())
        {
            foreach (var rule in scopeRules)
            {
                if (rule.Rule.Kind != kind) continue;
                if (access is { } requested && (rule.Rule.Access!.Value & requested) == 0) continue;
                var result = match(rule);
                if (result == PatternMatch.None) continue;
                matches.Add(new(subjectKind, subject, scope, rule.Rule, result));
                // A possible match decides only for deny: an uncertain allow cannot lift a deny.
                if (result == PatternMatch.Definite || rule.Rule.Effect == DenyRuleEffect.Deny)
                    verdicts[scope] = (rule, result);
            }
        }
        foreach (var scope in ReportOrder)
        {
            if (!verdicts.TryGetValue(scope, out var verdict) || verdict.Rule.Rule.Effect != DenyRuleEffect.Deny) continue;
            var rule = verdict.Rule.Rule;
            var uncertain = verdict.Match == PatternMatch.Possible;
            var kindName = DenyRuleNames.Kind(rule.Kind);
            var source = rule.Source == DenyRuleSource.ProjectFile ? $" from {ProjectRulesFile.RelativePath}" : "";
            var reason = uncertain
                ? $"{Capitalize(subjectKind)} '{TextBounds.BoundDiagnostic(subject, 300)}' ({construct}) contains a value computed at run time or an unexpanded glob that could match the {DenyRuleNames.Scope(scope)} {kindName} deny rule '{rule.Pattern}'{source}."
                : $"{Capitalize(subjectKind)} '{TextBounds.BoundDiagnostic(subject, 300)}' ({construct}) matches the {DenyRuleNames.Scope(scope)} {kindName} deny rule '{rule.Pattern}'{source}.";
            if (rule.Note.Length > 0) reason += " Rule note: " + TextBounds.BoundDiagnostic(rule.Note, 300);
            denials.Add(new(subjectKind, subject, construct, reason,
                uncertain ? "Write the value literally so it can be checked. " + suggestion : suggestion,
                scope, rule, uncertain));
            return; // One denial per subject: the most specific scope that denies.
        }
    }

    private static string Capitalize(string value) => value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value[1..];

    /// <summary>
    /// Normalizes a file tool's path argument the way the file tools resolve it: absolute
    /// paths inside the root become relative, dot segments are resolved lexically. Paths
    /// that leave the root return null; the tool itself refuses them.
    /// </summary>
    internal static string? NormalizeToolPath(string path, string workspace)
    {
        var mapped = WorkspacePathNormalization.Normalize(path, workspace, out _);
        if (string.IsNullOrWhiteSpace(mapped) || mapped.StartsWith('/') || mapped.Contains('\0')) return null;
        return BashCommandAnalyzer.NormalizeRelative(mapped.Replace('\\', '/'));
    }

    /// <summary>Root-relative path elements for a shell word, or null when it names a path outside the root.</summary>
    internal static WordElement[]? ShellPathElements(ShellWord word, ShellPathRoot? root)
    {
        if (word.Literal is { } literal)
        {
            var path = literal;
            if (path.Length == 0) return null;
            if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)) path = ".home" + path[1..];
            if (path.StartsWith('/'))
            {
                if (root is null || BashCommandAnalyzer.WorkspaceRelative(path, root) is not { } relative) return null;
                path = relative;
            }
            if (BashCommandAnalyzer.NormalizeRelative(path) is not { } normalized) return null;
            // Unquoted glob characters in literal text keep their glob meaning.
            if (!word.HasUnquotedGlob)
                return normalized.Select(character => new WordElement(WordElementKind.Char, character)).ToArray();
        }
        var elements = word.PathElements().ToList();
        var prefix = new StringBuilder();
        foreach (var element in elements)
        {
            if (element.Kind != WordElementKind.Char) break;
            prefix.Append(element.Char);
        }
        var text = prefix.ToString();
        var consumed = 0;
        string replacement = "";
        if (text == "~" || text.StartsWith("~/", StringComparison.Ordinal))
        {
            consumed = 1;
            replacement = ".home";
        }
        else if (text.StartsWith('/'))
        {
            if (root is null) return null;
            var matched = false;
            foreach (var candidate in new[] { root.ExecVisibleRoot, root.ServerRoot })
            {
                if (candidate is null) continue;
                var trimmed = candidate.TrimEnd('/') + "/";
                if (!text.StartsWith(trimmed, StringComparison.Ordinal)) continue;
                consumed = trimmed.Length;
                matched = true;
                break;
            }
            if (!matched) return null;
        }
        var rest = elements.Skip(consumed).ToList();
        // Drop leading "./" and repeated separators from the literal start.
        while (rest.Count >= 2 && rest[0] is { Kind: WordElementKind.Char, Char: '.' } && rest[1] is { Kind: WordElementKind.Char, Char: '/' })
            rest.RemoveRange(0, 2);
        while (rest.Count > 0 && rest[0] is { Kind: WordElementKind.Char, Char: '/' }) rest.RemoveAt(0);
        return replacement.Select(character => new WordElement(WordElementKind.Char, character)).Concat(rest).ToArray();
    }
}
