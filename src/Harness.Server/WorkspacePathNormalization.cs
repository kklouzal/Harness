/// <summary>
/// One policy for model-supplied workspace paths. Workspace tools take paths relative to the
/// conversation's execution root (<see cref="ExecutionRoot"/>), but exec shows that root at its
/// <c>/workspaces/...</c> path (its initial cwd: <c>/workspaces/&lt;agent-id&gt;</c> or
/// <c>/workspaces/projects/&lt;project-id&gt;/worktrees/&lt;conversation-id&gt;</c>), while server-side
/// tools open the same directory under the server's own workspace root. Models therefore often
/// send absolute exec paths.
/// </summary>
internal static class WorkspacePathNormalization
{
    /// <summary>The execution root as exec (and therefore the model) sees it.</summary>
    internal static string ExecVisibleRoot(string workspace) => ExecutionRootLayout.ExecVisiblePath(workspace);

    /// <summary>
    /// Converts an absolute path that lexically names a location inside the calling conversation's
    /// own execution root, as exec or the server sees it, to the equivalent workspace-relative path and
    /// returns a one-line <paramref name="note"/> for the tool result. Every other input,
    /// including relative paths, is returned unchanged with a null note.
    /// </summary>
    /// <remarks>
    /// The check is lexical: dot segments are resolved first, so
    /// <c>/workspaces/&lt;id&gt;/../&lt;other&gt;/x</c> and sibling prefixes such as
    /// <c>/workspaces/&lt;id&gt;x</c> stay outside and keep failing. It never consults the
    /// filesystem, so callers must still apply their normal confinement (openat2
    /// RESOLVE_BENEATH, symlink and reparse-point rejection) to the returned path exactly as
    /// they would to a relative path; no other workspace or symlink target becomes reachable.
    /// </remarks>
    internal static string Normalize(string path, string workspace, out string? note)
    {
        note = null;
        if (!Path.IsPathFullyQualified(path) || !TextBounds.IsPersistable(path)) return path;
        string fullPath;
        string serverRoot;
        try
        {
            fullPath = Path.GetFullPath(path);
            serverRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException
                                              or PathTooLongException)
        {
            return path;
        }

        foreach (var root in new[] { ExecVisibleRoot(serverRoot), serverRoot })
        {
            string relative;
            if (string.Equals(fullPath, root, StringComparison.Ordinal)
                || string.Equals(fullPath, root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                relative = ".";
            else if (fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                relative = fullPath[(root.Length + 1)..].TrimEnd(Path.DirectorySeparatorChar);
            else
                continue;
            note = $"Absolute path '{TextBounds.BoundDiagnostic(path, 300)}' was converted to the " +
                   $"workspace-relative path '{TextBounds.BoundDiagnostic(relative, 300)}'; use " +
                   "workspace-relative paths.";
            return relative;
        }
        return path;
    }

    /// <summary>Corrective message for an absolute path that does not name the execution root.</summary>
    internal static string OutsideWorkspaceMessage(string workspace) =>
        "Path must be relative to the workspace root (exec's initial directory " +
        $"{ExecVisibleRoot(workspace)}), for example 'src/app.py'. Absolute paths are accepted only " +
        "inside that directory; /tmp and other locations are not reachable here, so use '.tmp/' for " +
        "scratch files.";
}
