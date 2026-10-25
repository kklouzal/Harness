internal sealed record WorkspaceSettings(string RootPath)
{
    internal static WorkspaceSettings FromConfiguration(IConfiguration configuration)
    {
        var configured = configuration["Workspaces:RootPath"];
        if (string.IsNullOrWhiteSpace(configured))
        {
            throw new InvalidOperationException(
                "Required configuration 'Workspaces:RootPath' is missing or empty.");
        }

        if (!Path.IsPathFullyQualified(configured))
        {
            throw new InvalidOperationException(
                "Required configuration 'Workspaces:RootPath' must be an absolute path.");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured));
        if (root == Path.GetPathRoot(root))
        {
            throw new InvalidOperationException(
                "Required configuration 'Workspaces:RootPath' must not be a filesystem root.");
        }

        if (File.Exists(root))
        {
            throw new InvalidOperationException(
                "Required configuration 'Workspaces:RootPath' points to a file.");
        }

        Directory.CreateDirectory(root);
        return new WorkspaceSettings(root);
    }

    internal string EnsureAgentWorkspace(Guid agentId, Action<string>? afterDirectoryOpened = null)
    {
        var path = Path.GetFullPath(Path.Combine(RootPath, agentId.ToString("D")));
        var expectedPrefix = RootPath + Path.DirectorySeparatorChar;
        if (!path.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Derived agent workspace escaped the configured workspace root.");
        }

        using var workspace = WorkspaceFileSystem.OpenAgentWorkspace(RootPath, agentId);
        afterDirectoryOpened?.Invoke("workspace");
        using var home = workspace.EnsureDirectory(".home", "home");
        using var temporary = workspace.EnsureDirectory(".tmp", "temporary");
        using var tools = workspace.EnsureDirectory(".tools", "tools");
        afterDirectoryOpened?.Invoke(".tools");
        using var toolsBin = tools.EnsureDirectory("bin", "tools bin");
        afterDirectoryOpened?.Invoke(".tools/bin");
        MakeWorkspaceToolLinksPortable(path, toolsBin);
        workspace.EnsureNewFile(".gitignore",
            "# Harness-managed workspace runtime directories\n/.harness/\n/.tools/\n/.home/\n/.tmp/\n/.playwright*/\n"u8);
        return path;
    }

    private static void MakeWorkspaceToolLinksPortable(string workspace, WorkspaceFileSystem.DirectoryHandle toolsBin)
    {
        foreach (var name in toolsBin.EnumerateEntryNames())
        {
            var linkTarget = toolsBin.ReadSymbolicLink(name);
            if (linkTarget is null || !Path.IsPathFullyQualified(linkTarget)
                                   || !TryGetWorkspaceToolTarget(linkTarget, out var toolTarget))
                continue;

            var remountedTarget = Path.Combine(workspace, ".tools", toolTarget);
            var relativeTarget = Path.GetRelativePath(Path.Combine(workspace, ".tools", "bin"), remountedTarget);
            toolsBin.ReplaceSymbolicLink(name, relativeTarget);
        }
    }

    private static bool TryGetWorkspaceToolTarget(string linkTarget, out string toolTarget)
    {
        toolTarget = "";
        string[] segments;
        try
        {
            segments = Path.GetFullPath(linkTarget)
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException
                                          or PathTooLongException)
        {
            return false;
        }

        for (var index = 1; index < segments.Length - 1; index++)
        {
            if (!string.Equals(segments[index], ".tools", StringComparison.Ordinal)
                || !Guid.TryParseExact(segments[index - 1], "D", out _))
                continue;

            toolTarget = Path.Combine(segments[(index + 1)..]);
            return true;
        }

        return false;
    }
}
