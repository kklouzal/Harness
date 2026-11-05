/// <summary>
/// The server's view of workspace storage: a managed root holding one subtree per owner, plus state that
/// belongs to no owner and is never mounted into a Pod (the retirement quarantine). The owner's subtree is
/// what an execution container mounts at <c>/workspaces</c>, so everything below it keeps its layout.
/// </summary>
internal sealed record WorkspaceSettings(string ManagedRootPath)
{
    internal const string UsersDirectory = "users";

    /// <summary>
    /// Written by deployment provisioning on the real backing filesystem. Its absence means the store is not
    /// mounted here, so nothing may be created: an empty tree on the wrong disk would look like an owner with no files.
    /// </summary>
    internal const string BackingMarkerName = ".harness-backing";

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

        return new WorkspaceSettings(root);
    }

    /// <summary>Where this owner's tree is. Only a path: nothing is created or checked.</summary>
    internal string OwnerRoot(Guid owner) => owner == Guid.Empty
        ? throw new ArgumentException("An owner is required to locate a workspace.", nameof(owner))
        : Path.Combine(ManagedRootPath, UsersDirectory, owner.ToString("D"));

    internal OwnerWorkspace Owner(Guid owner) => new(OwnerRoot(owner));

    /// <summary>
    /// The owner's tree, created if this is their first use. Refused when the backing store is absent or
    /// <c>users</c> is not provisioned: there is no fallback to an empty directory.
    /// </summary>
    internal OwnerWorkspace EnsureOwner(Guid owner)
    {
        var workspace = Owner(owner);
        if (!File.Exists(Path.Combine(ManagedRootPath, BackingMarkerName)))
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StorageUnavailable,
                "Workspace storage is not available.");
        try
        {
            using var users = WorkspaceFileSystem.OpenExistingDirectoryChain(ManagedRootPath, [UsersDirectory]);
            using var _ = users.EnsureDirectory(owner.ToString("D"), "owner");
        }
        catch (IOException failure)
        {
            throw new OwnerRuntimeUnavailableException(OwnerRuntimeUnavailableException.StorageUnavailable,
                $"Workspace storage is not provisioned: {TextBounds.BoundDiagnostic(failure.Message, 200)}");
        }
        return workspace;
    }

    internal string EnsureAgentWorkspace(Guid owner, Guid agentId, Action<string>? afterDirectoryOpened = null) =>
        EnsureOwner(owner).EnsureAgentWorkspace(agentId, afterDirectoryOpened);
}

/// <summary>
/// One owner's tree: agent workspaces, projects, media. The server gets one from <see cref="WorkspaceSettings"/>;
/// an execution runtime has exactly one, the mount at <c>/workspaces</c>, and never learns whose it is.
/// </summary>
internal sealed record OwnerWorkspace(string RootPath)
{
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
