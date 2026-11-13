using System.Text.RegularExpressions;

// One frozen source as the window signals read it: kind, message role or tool name, tool status, and the user's text or
// the tool's command and arguments (bounded). SkillLearningStore.WindowSignalsAsync reads them from stored records.
internal sealed record SkillWindowSignal(string Kind, string? Name, string? Status, string Text);

// Deterministic skill signals, shared by skill learning and the post-run pass (round 14 design, "Detection"): an error
// then a fix in a window triggers its evaluation (measured on production windows and the eval set in
// review/feature-audit-20261111/skills-quality-r14.md); a user message that instructs a method marks a use as corrected.
internal static class SkillSignals
{
    // One window in AuditSampleRate that no detector flags is evaluated anyway, chosen by its job id, so the detectors'
    // miss rate stays measured: an approval in such a window is a detector miss (logged; jobs with Flag "audit").
    internal const int AuditSampleRate = 20;

    private static readonly Regex Instruction = new(
        @"(^|\b)(no[,.!]|nope\b|not (that|what|like)\b|instead\b|don'?t\b|do not\b|never\b|always\b|make sure\b|shouldn'?t\b|should\b|wrong\b|you need to\b|you have to\b|please use\b|use the\b|stop\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> DelegationTools = new(StringComparer.Ordinal)
        { "subagent", "team", "subagent_create", "subagent_status", "subagent_cancel", "subagent_wait" };

    internal static bool AuditSampled(Guid job, int rate) => rate > 0 && job.ToByteArray()[15] % rate == 0;

    private static SkillWindowSignal[] Tools(IReadOnlyList<SkillWindowSignal> window) =>
        window.Where(item => item.Kind == "job" || item.Kind == "tool" && item.Name is { } name && !DelegationTools.Contains(name)).ToArray();

    // A tool call that did not succeed followed by a successful call of the same tool.
    internal static bool ErrorThenFix(IReadOnlyList<SkillWindowSignal> window)
    {
        var tools = Tools(window);
        for (var index = 0; index < tools.Length; index++)
            if (tools[index].Status != "succeeded" && tools.Skip(index + 1).Any(later => later.Name == tools[index].Name && later.Status == "succeeded"))
                return true;
        return false;
    }

    // A user message that says how to do something: a correction or a procedure instruction.
    internal static bool Instructs(string userMessage) => Instruction.IsMatch(userMessage);

    // Null when the window's own records trigger an evaluation (an error then a fix); otherwise why not.
    internal static string? Trigger(IReadOnlyList<SkillWindowSignal> window) =>
        Tools(window).Length == 0 ? "no_tool_execution" : ErrorThenFix(window) ? null : "no_error_fix";
}
