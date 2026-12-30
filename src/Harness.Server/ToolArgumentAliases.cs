// Declared argument-name aliases for foreground tools, applied by
// ToolCallNormalizer before a tool's own parser runs.
//
// To declare aliases for a tool, add to its class:
//
//     // alias -> canonical top-level property. Justify each entry: which observed
//     // or highly likely spelling it accepts, and why it cannot mean anything else.
//     internal static readonly IReadOnlyDictionary<string, string> ArgumentAliases =
//         new Dictionary<string, string>(StringComparer.Ordinal) { ["timeout"] = "timeout_seconds" };
//
// and register it below as `[ExecTool.Name] = ExecTool.ArgumentAliases`.
//
// Contract (enforced when the normalizer first loads the catalog, and by
// ToolAdvertisingTests): the key is an advertised tool; each alias is a
// nonempty name that is not itself an advertised property of that tool; each
// canonical name is an advertised top-level property. Aliases are exact,
// case-sensitive property names. A call that supplies both an alias and its
// canonical property (or two aliases of one property) is rejected, never
// silently resolved. Each applied alias is reported to the model in the tool
// result. Do not alias security-relevant meaning changes (for example a path
// root, a permission or a broader destructive scope) — only spellings of the
// same argument.
internal static class ToolArgumentAliases
{
    internal static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ByTool =
        new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            [AskUserTool.Name] = AskUserTool.ArgumentAliases,
            [CronTools.EditName] = CronTools.ArgumentAliases,
            [ExecInteractiveTool.Name] = ExecInteractiveTool.ArgumentAliases,
            [ExecStatusTool.Name] = ExecStatusTool.ArgumentAliases,
            [ExecTool.Name] = ExecTool.ArgumentAliases,
            [FileTools.CreateName] = FileTools.CreateArgumentAliases,
            [FileTools.EditName] = FileTools.EditArgumentAliases,
            [FileTools.ReadName] = FileTools.ReadArgumentAliases,
            [GitTools.InspectName] = GitTools.InspectArgumentAliases,
            [MediaViewTool.Name] = MediaViewTool.ArgumentAliases,
            [SubagentTools.SubagentName] = SubagentTools.ArgumentAliases,
        };

    internal static IReadOnlyDictionary<string, string> For(string toolName) =>
        ByTool.TryGetValue(toolName, out var aliases) ? aliases : Empty;

    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>(StringComparer.Ordinal);

    // Returns one message per contract violation; empty when every registered map is valid.
    internal static IReadOnlyList<string> Validate(
        IReadOnlyList<HarnessToolDefinition> catalog,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> registry)
    {
        var violations = new List<string>();
        foreach (var (toolName, aliases) in registry)
        {
            var tool = catalog.FirstOrDefault(item => item.Name == toolName);
            if (tool is null)
            {
                violations.Add($"Aliases are registered for '{toolName}', which is not an advertised foreground tool.");
                continue;
            }
            var properties = tool.InputSchema.TryGetProperty("properties", out var declared)
                && declared.ValueKind == System.Text.Json.JsonValueKind.Object
                ? declared.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal)
                : [];
            foreach (var (alias, canonical) in aliases)
            {
                if (string.IsNullOrWhiteSpace(alias) || alias != alias.Trim())
                    violations.Add($"{toolName}: alias '{alias}' must be a nonblank property name without surrounding whitespace.");
                if (properties.Contains(alias))
                    violations.Add($"{toolName}: alias '{alias}' is already an advertised property.");
                if (!properties.Contains(canonical))
                    violations.Add($"{toolName}: alias '{alias}' targets '{canonical}', which is not an advertised property.");
            }
        }
        return violations;
    }
}
