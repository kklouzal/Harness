using System.Text.Json;

internal static class SubagentTools
{
    internal const string CreateName = "subagent_create";
    internal const string StatusName = "subagent_status";
    internal const string CancelName = "subagent_cancel";
    internal const string WaitName = "subagent_wait";
    internal const int MaxTitleCharacters = 100;
    internal const int MaxPromptCharacters = 16_000;
    private const int MaxArgumentsCharacters = (MaxTitleCharacters + MaxPromptCharacters) * 12 + 256;

    internal sealed record Arguments(string? Title = null, string? Prompt = null, Guid? SubagentId = null);

    internal const string SystemPrompt = """
        You are a subagent carrying out the isolated, bounded task in the supplied prompt.
        Your run is bounded to one hour. Do not schedule a continuation; report any blocker to the parent in your final answer.
        You do not inherit the parent's conversation transcript. Follow the supplied task and the applicable original agent instructions.
        You share the parent's workspace, permissions and available work tools. Coordinate through your assigned scope; avoid overlapping edits to shared files.
        You cannot delegate or create nested subagents. The parent remains responsible for orchestration and integration.
        Finish with a concise, useful summary for the parent, at most 8000 characters: what you changed or found, relevant files, evidence and tests actually run, failures, and any open items or blockers.
        Report partial progress and failures truthfully. Never claim unperformed work or unverified success. Your final response is returned to the parent.
        """;

    internal static readonly IReadOnlyList<HarnessToolDefinition> ToolDefinitions =
    [
        new(CreateName,
            "Start a subagent (helper agent) when asked to delegate, or for scoped research, implementation " +
            "or verification while you keep working or talking. Shares workspace/provider, not parent " +
            "history; avoid overlapping edits. Reports arrive automatically; verify/integrate them. Limits: " +
            "4 active/scope, 32 creations/turn, 1h/child.",
            JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    title = new { type = "string", minLength = 1, maxLength = MaxTitleCharacters, description = "Short descriptive task title." },
                    prompt = new { type = "string", minLength = 1, maxLength = MaxPromptCharacters, description = "Task, permitted scope, necessary facts, constraints and expected result; do not delegate new authorization." }
                },
                required = new[] { "title", "prompt" },
                additionalProperties = false
            }), RequiresStrictArguments: false),
        new(StatusName,
            "Inspect subagent progress/results, e.g. when asked how a child task is going: up to 8, " +
            "active/pending first; consumes reports. subagent_id reads one retained report. Automatic " +
            "reports avoid polling.",
            JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { subagent_id = new { type = "string", format = "uuid", description = "From subagent_create; omit to list children." } },
                additionalProperties = false
            })),
        new(CancelName,
            "Cancel obsolete/conflicting child work. No undo; check its report and execution_settled before assuming " +
            "cleanup.",
            JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { subagent_id = new { type = "string", format = "uuid" } },
                required = new[] { "subagent_id" },
                additionalProperties = false
            })),
        new(WaitName,
            "Yield when unfinished children block progress and no independent work remains. Final tool; reports resume " +
            "eligible work. Process an arrived report, not another wait.",
            JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false }))
    ];

    // Central argument-name aliases (alias -> canonical top-level property); only
    // subagent_create declares the canonical title. Common delegation tools (for example
    // a Task tool's description + prompt) use `description` for this short task label.
    internal static readonly IReadOnlyDictionary<string, string> ArgumentAliases =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["description"] = "title" };

    internal static bool IsKnown(string name) => name is CreateName or StatusName or CancelName or WaitName;

    internal static bool TryParseArguments(string name, string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        if (!IsKnown(name))
        {
            error = "Unknown subagent tool.";
            return false;
        }
        if (json.Length > MaxArgumentsCharacters)
        {
            error = $"{name} arguments exceed the bounded JSON input size.";
            return false;
        }
        string[] allowed = name switch
        {
            CreateName => ["title", "prompt"],
            StatusName or CancelName => ["subagent_id"],
            _ => []
        };
        if (!AttachmentToolJson.TryParseObject(json, name, allowed, out var document, out error))
            return false;
        using (document)
        {
            var root = document.RootElement;
            if (name == CreateName)
            {
                if (!TryText(root, "title", MaxTitleCharacters, out var title, out error)
                    || !TryText(root, "prompt", MaxPromptCharacters, out var prompt, out error))
                    return false;
                arguments = new(title, prompt);
                return true;
            }
            Guid? id = null;
            if (root.TryGetProperty("subagent_id", out var value))
            {
                if (value.ValueKind != JsonValueKind.String
                    || !Guid.TryParseExact(value.GetString(), "D", out var parsed)
                    || parsed == Guid.Empty)
                {
                    error = $"{name} subagent_id must be a nonempty UUID in hyphenated form.";
                    return false;
                }
                id = parsed;
            }
            else if (name == CancelName)
            {
                error = $"{name} requires subagent_id.";
                return false;
            }
            arguments = new(SubagentId: id);
            return true;
        }
    }

    private static bool TryText(JsonElement root, string property, int maximum, out string? text, out string? error)
    {
        text = null;
        error = $"{CreateName} {property} must be a trimmed nonblank string of 1 to {maximum} Unicode characters.";
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            return false;
        var candidate = value.GetString()!.Trim();
        if (candidate.Length == 0 || candidate.Contains('\0') || candidate.EnumerateRunes().Count() > maximum)
            return false;
        text = candidate;
        error = null;
        return true;
    }
}
