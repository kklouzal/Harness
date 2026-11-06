using System.Collections.ObjectModel;

/// <summary>
/// Landlock access class of one sandbox policy rule (launcher <c>--policy</c> wire classes):
/// <c>rw</c> every handled right, <c>ro</c> read files/directories, <c>rx</c> read plus execute,
/// <c>tmp</c> writable without execute or device creation (the fixed <c>/tmp</c> rule's rights).
/// </summary>
internal enum ExecSandboxAccess { ReadWrite, ReadOnly, ReadExecute, Temporary }

internal sealed record ExecSandboxRule(string Path, ExecSandboxAccess Access)
{
    internal string WireClass => Access switch
    {
        ExecSandboxAccess.ReadWrite => "rw",
        ExecSandboxAccess.ReadOnly => "ro",
        ExecSandboxAccess.ReadExecute => "rx",
        ExecSandboxAccess.Temporary => "tmp",
        _ => throw new ArgumentOutOfRangeException(nameof(Access))
    };

    internal static bool TryParseClass(string text, out ExecSandboxAccess access)
    {
        access = text switch
        {
            "rw" => ExecSandboxAccess.ReadWrite,
            "ro" => ExecSandboxAccess.ReadOnly,
            "rx" => ExecSandboxAccess.ReadExecute,
            "tmp" => ExecSandboxAccess.Temporary,
            _ => (ExecSandboxAccess)(-1)
        };
        return Enum.IsDefined(access);
    }
}

/// <summary>
/// Root-specific filesystem policy for a non-agent execution root. The fixed system rules (tools,
/// configuration, devices, <c>/tmp</c>) are owned by each sandbox implementation and are identical
/// for every root; a policy replaces only the implicit "workspace is writable" rule of agent roots.
/// <see cref="Environment"/> is the root's additional command environment (dependency caches).
/// </summary>
internal sealed record ExecSandboxPolicy(
    IReadOnlyList<ExecSandboxRule> Rules,
    IReadOnlyList<KeyValuePair<string, string>> Environment,
    bool DenyNetwork = false)
{
    internal const string Argument = "--policy";
    internal const string NoNetworkArgument = "--no-network";
    internal const int MaximumRules = 32;

    /// <summary>
    /// Optional <c>--no-network</c> (<see cref="DenyNetwork"/>: TCP bind/connect denied by Landlock
    /// on ABI 4+ kernels), then the counted argv block <c>--policy COUNT CLASS PATH ...</c>. Each
    /// entry is its own argument, so a path can never be confused with the command text that
    /// follows the workspace.
    /// </summary>
    internal void AppendArguments(Collection<string> arguments)
    {
        if (Rules.Count is < 1 or > MaximumRules)
            throw new InvalidOperationException("Sandbox policy rule count is outside its supported range.");
        if (DenyNetwork) arguments.Add(NoNetworkArgument);
        arguments.Add(Argument);
        arguments.Add(Rules.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var rule in Rules)
        {
            arguments.Add(rule.WireClass);
            arguments.Add(rule.Path);
        }
    }

    /// <summary>Strict inverse of <see cref="AppendArguments"/> for the managed sandbox entry point.</summary>
    internal static bool TryParseArguments(IReadOnlyList<string> arguments, int start,
        out IReadOnlyList<ExecSandboxRule>? rules, out int next)
    {
        rules = null;
        next = start;
        if (start + 1 >= arguments.Count || arguments[start] != Argument) return false;
        var countText = arguments[start + 1];
        if (countText.Length is < 1 or > 2 || countText[0] == '0' || !countText.All(char.IsAsciiDigit))
            return false;
        var count = int.Parse(countText, System.Globalization.CultureInfo.InvariantCulture);
        if (count > MaximumRules || start + 2 + 2 * count > arguments.Count) return false;
        var parsed = new ExecSandboxRule[count];
        for (var index = 0; index < count; index++)
        {
            if (!ExecSandboxRule.TryParseClass(arguments[start + 2 + 2 * index], out var access)) return false;
            parsed[index] = new(arguments[start + 3 + 2 * index], access);
        }
        rules = parsed;
        next = start + 2 + 2 * count;
        return true;
    }

    /// <summary>
    /// Scope check shared by both sandbox implementations: a policy workspace is a project
    /// directory or one of its worktrees, and every rule path is that project directory or lies
    /// beneath it, lexically canonical. Symbolic links are refused separately when each rule is
    /// opened. Returns the project directory, or null when the shape is invalid.
    /// </summary>
    internal static string? ValidateScope(string workspace, IReadOnlyList<ExecSandboxRule> rules)
    {
        if (!IsCanonicalAbsolute(workspace)) return null;
        var segments = workspace.Split('/');
        int projectIndex;
        if (segments.Length >= 4 && segments[^2] == ExecutionRootLayout.ProjectsDirectory && ExecutionRootLayout.IsCanonicalGuid(segments[^1]))
            projectIndex = segments.Length - 1;
        else if (segments.Length >= 6 && segments[^4] == ExecutionRootLayout.ProjectsDirectory
                 && ExecutionRootLayout.IsCanonicalGuid(segments[^3]) && segments[^2] == ExecutionRootLayout.WorktreesDirectory
                 && ExecutionRootLayout.IsCanonicalGuid(segments[^1]))
            projectIndex = segments.Length - 3;
        else
            return null;
        var project = string.Join('/', segments[..(projectIndex + 1)]);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (!IsCanonicalAbsolute(rule.Path) || !paths.Add(rule.Path)
                || rule.Path != project && !rule.Path.StartsWith(project + "/", StringComparison.Ordinal))
                return null;
        }
        return project;
    }

    private static bool IsCanonicalAbsolute(string path) =>
        path.Length is > 1 and < 4096 && path[0] == '/' && path[^1] != '/' && TextBounds.IsPersistable(path)
        && path[1..].Split('/').All(segment => segment is not ("" or "." or ".."));
}

/// <summary>A root the execution runtime prepared: where commands start, and the policy that confines them.</summary>
internal sealed record PreparedSandboxRoot(
    ExecRootDescriptor Descriptor,
    string WorkingDirectory,
    ExecSandboxPolicy? Policy,
    string? GitDirectory,
    string? GitCommonDirectory,
    string? GitWorkTree);

/// <summary>
/// The execution runtime's mapping from a validated <see cref="ExecRootDescriptor"/> to its directories and policy
/// (PHASE2-DESIGN D2 "Sandbox policy"). IDs map deterministically through
/// <see cref="ExecutionRootLayout"/>; every directory is opened on owned descriptors with symbolic
/// links refused, and the runtime directories a policy names are created before the launcher
/// re-validates them.
/// </summary>
internal static class ExecSandboxRoots
{
    // D1.4 per-worktree runtime directories. The plan policy keeps exactly
    // these writable inside an otherwise read-only, executable worktree.
    internal static readonly string[][] PlanWritableDirectories =
    [
        [".harness", "plans"], [".harness", "exec-output"], [".harness", "exec-jobs"], [".home"], [".tmp"]
    ];


    private static readonly string[][] RuntimeDirectories = [[".tools", "bin"]];

    internal static PreparedSandboxRoot Prepare(OwnerWorkspace workspaces, ExecRootDescriptor root)
    {
        ExecRootDescriptor.Validate(root, allowAgent: true, allowWorktree: true, allowProject: true);
        return root.Kind switch
        {
            ExecRootDescriptor.AgentKind => new(root, workspaces.EnsureAgentWorkspace(root.AgentId), null, null, null, null),
            ExecRootDescriptor.WorktreeKind => PrepareWorktree(workspaces, root),
            _ => PrepareProject(workspaces, root)
        };
    }

    private static PreparedSandboxRoot PrepareWorktree(OwnerWorkspace workspaces, ExecRootDescriptor root)
    {
        var projectId = root.ProjectId!.Value;
        var conversationId = root.ConversationId!.Value;
        var projectPath = Path.Combine(workspaces.RootPath, ExecutionRootLayout.ProjectsDirectory, projectId.ToString("D"));
        var repository = Path.Combine(projectPath, ExecutionRootLayout.RepositoryDirectory);
        var administration = Path.Combine(repository, ExecutionRootLayout.WorktreesDirectory, conversationId.ToString("D"));
        var worktree = Path.Combine(projectPath, ExecutionRootLayout.WorktreesDirectory, conversationId.ToString("D"));
        var caches = Path.Combine(projectPath, ExecutionRootLayout.CachesDirectory);
        var plan = root.Mode == ExecRootDescriptor.PlanMode;
        var rules = new List<ExecSandboxRule>();
        try
        {
            // Validate the whole git layout before creating anything, so a
            // refused root is left exactly as found.
            using var project = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.RootPath,
                ExecutionRootLayout.ProjectSegments(projectId));
            using var repositoryHandle = project.OpenExistingDirectory(ExecutionRootLayout.RepositoryDirectory);
            using (var administrations = repositoryHandle.OpenExistingDirectory(ExecutionRootLayout.WorktreesDirectory))
            using (administrations.OpenExistingDirectory(conversationId.ToString("D"))) { }
            using (repositoryHandle.OpenExistingDirectory("objects")) { }
            using (repositoryHandle.OpenExistingDirectory("refs")) { }
            using var worktrees = project.OpenExistingDirectory(ExecutionRootLayout.WorktreesDirectory);
            using var tree = worktrees.OpenExistingDirectory(conversationId.ToString("D"));

            foreach (var directory in RuntimeDirectories.Concat(PlanWritableDirectories))
                EnsureChain(tree, directory);
            rules.Add(new(worktree, plan ? ExecSandboxAccess.ReadExecute : ExecSandboxAccess.ReadWrite));
            if (plan)
            {
                // A plan-writable file that is a hard link to a tracked worktree or git file
                // would let a plan-mode write reach it (Landlock authorizes by path, not inode),
                // defeating the read-only worktree. Break such links before the policy grants
                // write; the switch to plan already cancelled this conversation's Build processes.
                foreach (var directory in PlanWritableDirectories)
                    BreakSharedHardLinks(tree, directory);
                rules.AddRange(PlanWritableDirectories.Select(directory =>
                    new ExecSandboxRule(Path.Combine([worktree, .. directory]), ExecSandboxAccess.ReadWrite)));
            }

            rules.Add(new(repository, ExecSandboxAccess.ReadOnly));
            if (!plan)
            {
                // Shared history the conversation writes; root config, HEAD,
                // packed-refs, hooks and info stay read-only (D2).
                using (repositoryHandle.EnsureDirectory("logs", "repository logs")) { }
                rules.Add(new(Path.Combine(repository, "objects"), ExecSandboxAccess.ReadWrite));
                rules.Add(new(Path.Combine(repository, "refs"), ExecSandboxAccess.ReadWrite));
                rules.Add(new(Path.Combine(repository, "logs"), ExecSandboxAccess.ReadWrite));
                rules.Add(new(administration, ExecSandboxAccess.ReadWrite));
                using var rerere = repositoryHandle.TryOpenExistingDirectory("rr-cache");
                if (rerere is not null) rules.Add(new(Path.Combine(repository, "rr-cache"), ExecSandboxAccess.ReadWrite));
            }

            using var cacheRoot = project.EnsureDirectory(ExecutionRootLayout.CachesDirectory, "project caches");
            if (plan) rules.Add(new(caches, ExecSandboxAccess.ReadOnly));
            foreach (var (directory, _) in ExecutionRootLayout.Caches)
            {
                using (cacheRoot.EnsureDirectory(directory, "project cache")) { }
                if (!plan) rules.Add(new(Path.Combine(caches, directory), ExecSandboxAccess.ReadWrite));
            }
        }
        catch (IOException failure)
        {
            throw new InvalidOperationException(
                $"Coding worktree for conversation {conversationId:D} is unavailable or not a plain directory layout; no command was run.",
                failure);
        }
        var environment = ExecutionRootLayout.Caches
            .SelectMany(cache => cache.Variables.Select(variable =>
                KeyValuePair.Create(variable, Path.Combine(caches, cache.Directory))))
            .Append(KeyValuePair.Create("UV_LINK_MODE", "hardlink"))
            .ToArray();
        return new(root, worktree, new(rules, environment), administration, repository, worktree);
    }

    private static PreparedSandboxRoot PrepareProject(OwnerWorkspace workspaces, ExecRootDescriptor root)
    {
        var projectId = root.ProjectId!.Value;
        var projectPath = Path.Combine(workspaces.RootPath, ExecutionRootLayout.ProjectsDirectory, projectId.ToString("D"));
        try
        {
            using var workspaceRoot = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.RootPath, []);
            using var projects = workspaceRoot.EnsureDirectory(ExecutionRootLayout.ProjectsDirectory, "projects");
            using (projects.EnsureDirectory(projectId.ToString("D"), "project")) { }
        }
        catch (IOException failure)
        {
            throw new InvalidOperationException(
                $"Project {projectId:D} directory is unavailable or not a plain directory; no git command was run.", failure);
        }
        return new(root, projectPath, new([new(projectPath, ExecSandboxAccess.ReadWrite)], []),
            Path.Combine(projectPath, ExecutionRootLayout.RepositoryDirectory), null, null);
    }

    // Walks to the parent of a plan-writable chain on owned descriptors and makes its leaf
    // tree private (no hard links shared outside it). Bounds match the file tools' scan budget.
    private static void BreakSharedHardLinks(WorkspaceFileSystem.DirectoryHandle root, string[] names)
    {
        const long maximumEntries = 100_000;
        const long maximumFileBytes = 256L * 1024 * 1024;
        var current = root;
        var owned = new List<WorkspaceFileSystem.DirectoryHandle>();
        try
        {
            foreach (var name in names[..^1])
            {
                current = current.OpenExistingDirectory(name);
                owned.Add(current);
            }
            current.BreakSharedHardLinks(names[^1], maximumEntries, maximumFileBytes);
        }
        finally
        {
            foreach (var handle in owned) handle.Dispose();
        }
    }

    private static void EnsureChain(WorkspaceFileSystem.DirectoryHandle root, string[] names)
    {
        var current = root.EnsureDirectory(names[0], "worktree runtime");
        try
        {
            foreach (var name in names[1..])
            {
                var next = current.EnsureDirectory(name, "worktree runtime");
                current.Dispose();
                current = next;
            }
        }
        finally { current.Dispose(); }
    }
}
