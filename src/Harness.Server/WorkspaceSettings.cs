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
        RejectLinkChain(root, "workspace root");
        return new WorkspaceSettings(root);
    }

    internal string EnsureAgentWorkspace(Guid agentId)
    {
        RejectLinkChain(RootPath, "workspace root");
        var path = Path.GetFullPath(Path.Combine(RootPath, agentId.ToString("D")));
        var expectedPrefix = RootPath + Path.DirectorySeparatorChar;
        if (!path.StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Derived agent workspace escaped the configured workspace root.");
        }

        if (File.Exists(path))
        {
            throw new InvalidOperationException("Derived agent workspace path points to a file.");
        }

        Directory.CreateDirectory(path);
        RejectLinkChain(RootPath, "workspace root");
        RejectLink(new DirectoryInfo(path), "agent workspace");
        return path;
    }

    private static void RejectLink(DirectoryInfo directory, string description)
    {
        directory.Refresh();
        if (directory.LinkTarget is not null
            || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException($"Configured {description} must not be a symbolic link or reparse point.");
        }
    }

    private static void RejectLinkChain(string path, string description)
    {
        DirectoryInfo? current = new(path);
        while (current is not null)
        {
            RejectLink(current, description);
            current = current.Parent;
        }
    }
}
