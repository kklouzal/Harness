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

    internal string EnsureAgentWorkspace(Guid agentId)
    {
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
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Derived agent workspace path must not be a symbolic link or reparse point.");
        var home = Path.Combine(path, ".home");
        if (File.Exists(home))
        {
            throw new InvalidOperationException("Derived agent workspace home path points to a file.");
        }

        Directory.CreateDirectory(home);
        var temporary = Path.Combine(path, ".tmp");
        if (File.Exists(temporary))
            throw new InvalidOperationException("Derived agent workspace temporary path points to a file.");
        Directory.CreateDirectory(temporary);
        var toolsBin = Path.Combine(path, ".tools", "bin");
        if (File.Exists(toolsBin))
        {
            throw new InvalidOperationException("Derived agent workspace tools path points to a file.");
        }

        Directory.CreateDirectory(toolsBin);
        return path;
    }
}
