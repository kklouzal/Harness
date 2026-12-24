using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>
/// Expires the files the pinned CLI names itself in an agent workspace's <c>.playwright-cli/</c>: page snapshots,
/// console logs, screenshots, videos and traces (docs/browser.md). Every page load leaves some, and nothing else
/// removes them. The time is the one in the name. Any other name stays: the agent chose it, or it is a download or a
/// saved login.
/// </summary>
internal static partial class PlaywrightOutputRetention
{
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(7);
    private const string TracesDirectory = "traces";
    private const string TraceResources = "resources";

    /// <summary>Deletes the expired files of one agent workspace; the number deleted. No link is followed.</summary>
    internal static int Sweep(string agentWorkspace, DateTimeOffset now)
    {
        using var workspace = WorkspaceFileSystem.OpenParentIfExists(agentWorkspace, PlaywrightWorktreeMirror.DirectoryName);
        using var directory = workspace?.TryOpenExistingDirectory(PlaywrightWorktreeMirror.DirectoryName);
        if (directory is null) return 0;
        var deleted = DeleteExpired(directory, name => SavedAt(OutputName().Match(name)), now);
        using var traces = directory.TryOpenExistingDirectory(TracesDirectory);
        if (traces is null) return deleted;
        deleted += DeleteExpired(traces, name => TraceName().Match(name) is { Success: true } trace
            && long.TryParse(trace.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds)
                ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null, now);
        // Traces share their resources, a copy under another name included, and a new trace reuses an older one's: they go
        // when nothing is left beside them.
        if (traces.EnumerateEntryNames().All(name => name == TraceResources)) traces.DeleteTree(TraceResources);
        return deleted;
    }

    private static int DeleteExpired(WorkspaceFileSystem.DirectoryHandle directory, Func<string, DateTimeOffset?> savedAt, DateTimeOffset now)
    {
        var expired = directory.EnumerateEntryNames().Where(name => now - savedAt(name) >= Retention).ToArray();
        return expired.Count(name => directory.Inspect(name).Kind == WorkspaceFileSystem.EntryKind.RegularFile && directory.TryDeleteFile(name));
    }

    private static DateTimeOffset? SavedAt(Match name) =>
        name.Success && DateTimeOffset.TryParseExact(name.Groups[1].ValueSpan, "yyyy-MM-dd'T'HH-mm-ss-fff'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var saved) ? saved : null;

    // The CLI's own "<prefix>-<ISO time with dashes>.<extension>"; a recording's further tabs add "-1", "-2". Its
    // storage-state files are logins an agent may still load, so they are not in the list.
    [GeneratedRegex(@"^(?:page|element|console|network|request|response|result|find|annotations(?:-[0-9]{1,3})?|video)-([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}-[0-9]{2}-[0-9]{2}-[0-9]{3}Z)(?:-[0-9]{1,3})?\.[a-z0-9]{1,8}\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex OutputName();

    [GeneratedRegex(@"^trace-([0-9]{13})(?:-chunk[0-9]{1,4})?\.(?:trace|network|stacks)\z", RegexOptions.CultureInvariant)]
    private static partial Regex TraceName();
}
