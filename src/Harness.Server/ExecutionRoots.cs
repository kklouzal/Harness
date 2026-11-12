/// <summary>
/// One execution root per conversation: the agent workspace, or the coding conversation's project
/// worktree. Every server-side derivation of "where this conversation's tools and commands run"
/// goes through <see cref="ExecutionRootResolver"/>, and the execution runtime maps the same
/// <see cref="ExecRootDescriptor"/> to the same layout (<see cref="ExecutionRootLayout"/>), so the
/// server never sends raw filesystem paths across the execution boundary.
/// </summary>
internal enum ExecutionRootKind { Agent, Worktree }

internal enum CodingMode { Build, Plan }

internal sealed record ExecutionRoot(
    ExecutionRootKind Kind,
    Guid OwnerUserId,
    Guid AgentId,
    Guid? ProjectId,
    Guid? CodingConversationId,
    string ServerPath,
    string ExecPath,
    CodingMode Mode)
{
    internal ExecRootDescriptor Descriptor => Kind == ExecutionRootKind.Agent
        ? ExecRootDescriptor.Agent(OwnerUserId, AgentId)
        : ExecRootDescriptor.Worktree(OwnerUserId, AgentId, ProjectId!.Value, CodingConversationId!.Value, Mode);

    internal string ManagedAreaDirectory(string area) =>
        ExecutionRootLayout.ManagedAreaDirectory(Kind == ExecutionRootKind.Worktree, area);

    /// <summary>
    /// The server path of the agent workspace, where the browser runs in every conversation (docs/browser.md): this
    /// root for an agent root, else the owner tree's agent directory, above a worktree's fixed four segments
    /// (<see cref="ExecutionRootLayout.WorktreeSegments"/>). A path only: nothing is created or checked.
    /// </summary>
    internal string AgentServerPath
    {
        get
        {
            if (Kind == ExecutionRootKind.Agent) return ServerPath;
            var ownerRoot = ServerPath;
            for (var level = 0; level < ExecutionRootLayout.WorktreeSegments(ProjectId!.Value, CodingConversationId!.Value).Length; level++)
                ownerRoot = Path.GetDirectoryName(ownerRoot)!;
            return Path.Combine(ownerRoot, ExecutionRootLayout.AgentRelativePath(AgentId));
        }
    }
}

/// <summary>Coding binding of one coding conversation (the projects slice supplies the store).</summary>
internal sealed record CodingRootBinding(Guid ProjectId, Guid CodingConversationId, CodingMode Mode);

/// <summary>
/// Source of coding-conversation bindings. Contract for implementations:
/// <see cref="FindCodingConversationAsync"/> returns the binding of exactly that conversation, and
/// must keep returning it for as long as its worktree exists (job-log readers and attachment
/// retirement resolve roots of deleted or finished conversations through it);
/// <see cref="FindSubagentParentAsync"/> returns <c>team_members.parent_conversation_id</c> for a
/// child conversation. Both return null when absent; failures propagate.
/// </summary>
internal interface ICodingRootSource
{
    Task<CodingRootBinding?> FindCodingConversationAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken);

    Task<Guid?> FindSubagentParentAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken);
}

/// <summary>No coding conversations exist: every conversation executes in its agent workspace.</summary>
internal sealed class NoCodingRootSource : ICodingRootSource
{
    internal static readonly NoCodingRootSource Instance = new();

    public Task<CodingRootBinding?> FindCodingConversationAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        Task.FromResult<CodingRootBinding?>(null);

    public Task<Guid?> FindSubagentParentAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken) =>
        Task.FromResult<Guid?>(null);
}

internal sealed class ExecutionRootResolver(WorkspaceSettings workspaces, ICodingRootSource codingRoots,
    IProjectTreeGate? projectTrees = null)
{
    // Subagents cannot create subagents today (depth 1); the bound only stops a
    // corrupt parent cycle from looping while resolving a root.
    internal const int MaximumSubagentDepth = 8;

    internal WorkspaceSettings Workspaces { get; } = workspaces;

    /// <summary>
    /// Resolves without filesystem effects: a coding conversation, or a subagent child of one, is
    /// its worktree; everything else is the agent workspace. Readers that must not create or
    /// repair a root use this; executors call <see cref="Prepare"/> on the result. A worktree of a
    /// project whose remote share is offline is refused here (<see cref="ProjectStorageOfflineException"/>),
    /// before anything touches the tree; there is no fallback to the agent workspace.
    /// </summary>
    internal async Task<ExecutionRoot> ResolveAsync(Guid ownerUserId, Guid agentId, Guid conversationId, CancellationToken cancellationToken)
    {
        if (agentId == Guid.Empty || conversationId == Guid.Empty)
            throw new ArgumentException("Execution root resolution requires agent and conversation IDs.");
        var current = conversationId;
        for (var depth = 0; ; depth++)
        {
            if (await codingRoots.FindCodingConversationAsync(ownerUserId, current, cancellationToken) is { } binding)
            {
                if (projectTrees is not null) await projectTrees.RequireTreeAvailableAsync(ownerUserId, binding.ProjectId, cancellationToken);
                return Worktree(ownerUserId, agentId, binding);
            }
            if (depth == MaximumSubagentDepth)
                throw new InvalidOperationException(
                    "Subagent parent chain exceeds its supported depth; no execution root was resolved.");
            if (await codingRoots.FindSubagentParentAsync(ownerUserId, current, cancellationToken) is not { } parent)
                return Agent(ownerUserId, agentId);
            if (parent == Guid.Empty || parent == current)
                throw new InvalidOperationException("Subagent parent mapping is invalid; no execution root was resolved.");
            current = parent;
        }
    }

    internal ExecutionRoot Agent(Guid ownerUserId, Guid agentId)
    {
        if (agentId == Guid.Empty) throw new ArgumentException("Agent ID is required.", nameof(agentId));
        var relative = ExecutionRootLayout.AgentRelativePath(agentId);
        return new(ExecutionRootKind.Agent, ownerUserId, agentId, null, null, ServerPath(ownerUserId, relative),
            ExecutionRootLayout.ExecPath(relative), CodingMode.Build);
    }

    private ExecutionRoot Worktree(Guid ownerUserId, Guid agentId, CodingRootBinding binding)
    {
        if (binding.ProjectId == Guid.Empty || binding.CodingConversationId == Guid.Empty
            || !Enum.IsDefined(binding.Mode))
            throw new InvalidOperationException("Coding conversation binding is invalid; no execution root was resolved.");
        var relative = ExecutionRootLayout.WorktreeRelativePath(binding.ProjectId, binding.CodingConversationId);
        return new(ExecutionRootKind.Worktree, ownerUserId, agentId, binding.ProjectId, binding.CodingConversationId,
            ServerPath(ownerUserId, relative), ExecutionRootLayout.ExecPath(relative), binding.Mode);
    }

    /// <summary>
    /// Makes the root usable by server-side tools. The agent workspace is created/repaired as
    /// before; a worktree is created only by the project's git setup, so a missing, replaced or
    /// symbolic-link worktree is an explicit failure here rather than a silently recreated directory.
    /// </summary>
    internal ExecutionRoot Prepare(ExecutionRoot root)
    {
        if (root.Kind == ExecutionRootKind.Agent)
        {
            _ = Workspaces.EnsureAgentWorkspace(root.OwnerUserId, root.AgentId);
            return root;
        }
        try
        {
            using var _ = WorkspaceFileSystem.OpenExistingDirectoryChain(Workspaces.OwnerRoot(root.OwnerUserId),
                ExecutionRootLayout.WorktreeSegments(root.ProjectId!.Value, root.CodingConversationId!.Value));
        }
        catch (IOException failure)
        {
            // Callers that know the branch refuse a removed (merged or abandoned) worktree before
            // this with its own reason (CodingRunHooks.EnsureWorktreeAsync); here the directory
            // itself is missing or replaced, which may also be that removal.
            throw new InvalidOperationException(
                $"Coding worktree for conversation {root.CodingConversationId:D} is unavailable; no tool or command was run. " +
                "A merged or abandoned conversation's worktree is removed (start a new conversation or fork one from a checkpoint); " +
                "otherwise the project's worktree needs repair.", failure);
        }
        return root;
    }

    private string ServerPath(Guid ownerUserId, string relative) =>
        Path.Combine(Workspaces.OwnerRoot(ownerUserId), relative.Replace('/', Path.DirectorySeparatorChar));
}

/// <summary>
/// The fixed layout of one owner's tree, shared by the server (under <c>Workspaces:RootPath</c>/users/&lt;owner&gt;)
/// and that owner's execution container (under <c>/workspaces</c>). IDs are GUIDs in "D" format, so every derived path is
/// a fixed sequence of known names and canonical GUIDs.
/// </summary>
internal static class ExecutionRootLayout
{
    internal const string ProjectsDirectory = Harness.Storage.StoreLayout.ProjectsDirectory;
    internal const string WorktreesDirectory = "worktrees";
    internal const string RepositoryDirectory = "repo.git";
    internal const string CachesDirectory = "caches";

    /// <summary>
    /// Every entry Harness creates in a project directory. On a share verified empty at creation
    /// they are Harness's own, which is what lets an unfinished creation remove exactly them.
    /// </summary>
    internal static readonly IReadOnlyList<string> ProjectEntries = [RepositoryDirectory, WorktreesDirectory, CachesDirectory];

    /// <summary>Per-project dependency caches (D1.3) and the environment that selects them.</summary>
    internal static readonly IReadOnlyList<(string Directory, string[] Variables)> Caches =
    [
        ("npm", ["npm_config_cache"]),
        ("pnpm-store", ["npm_config_store_dir"]),
        ("uv", ["UV_CACHE_DIR"]),
        ("pip", ["PIP_CACHE_DIR"]),
        ("nuget", ["NUGET_PACKAGES"]),
        ("ccache", ["CCACHE_DIR"])
    ];

    internal static string AgentRelativePath(Guid agentId) => agentId.ToString("D");

    internal static string ProjectRelativePath(Guid projectId) => $"{ProjectsDirectory}/{projectId:D}";

    internal static string WorktreeRelativePath(Guid projectId, Guid conversationId) =>
        $"{ProjectRelativePath(projectId)}/{WorktreesDirectory}/{conversationId:D}";

    internal static string[] ProjectSegments(Guid projectId) => [ProjectsDirectory, projectId.ToString("D")];

    internal static string[] WorktreeSegments(Guid projectId, Guid conversationId) =>
        [ProjectsDirectory, projectId.ToString("D"), WorktreesDirectory, conversationId.ToString("D")];

    internal static string ExecPath(string relative) => $"{ExecRuntimeHost.DefaultWorkspaceRoot}/{relative}";

    /// <summary>
    /// Root-relative directory of a Harness-managed attachment area (<c>inbox</c> uploads,
    /// <c>outbox</c> tool attachments). Worktrees keep them under the excluded <c>.harness/</c>
    /// directory so they never appear as repository content or in snapshots.
    /// </summary>
    internal static string ManagedAreaDirectory(bool worktree, string area) => area is "inbox" or "outbox"
        ? worktree ? $".harness/{area}" : area
        : throw new ArgumentException("Managed attachment area is unknown.", nameof(area));

    /// <summary>Lexical form of <see cref="ManagedAreaDirectory(bool, string)"/> for a server-side root path.</summary>
    internal static string ManagedAreaDirectory(string serverRoot, string area) =>
        ManagedAreaDirectory(WorktreeSuffix(serverRoot) is not null, area);

    /// <summary>
    /// The exec-visible path of a server-side root, derived lexically from the two layouts: a
    /// worktree keeps its <c>projects/&lt;p&gt;/worktrees/&lt;c&gt;</c> suffix and an agent workspace its
    /// last segment.
    /// </summary>
    internal static string ExecVisiblePath(string serverRoot)
    {
        if (WorktreeSuffix(serverRoot) is { } worktree) return ExecPath(worktree);
        var segments = Path.TrimEndingDirectorySeparator(Path.GetFullPath(serverRoot))
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return ExecPath(segments.Length == 0 ? "" : segments[^1]);
    }

    // "projects/<p>/worktrees/<c>" when the path ends in a worktree layout.
    private static string? WorktreeSuffix(string serverRoot)
    {
        var segments = Path.TrimEndingDirectorySeparator(Path.GetFullPath(serverRoot))
            .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 4
               && segments[^4] == ProjectsDirectory && IsCanonicalGuid(segments[^3])
               && segments[^2] == WorktreesDirectory && IsCanonicalGuid(segments[^1])
            ? string.Join('/', segments[^4..])
            : null;
    }

    // A layout ID component: the lower-case hyphenated form, exactly as the layout writes it.
    internal static bool IsCanonicalGuid(string text) =>
        Guid.TryParseExact(text, "D", out var value) && value.ToString("D") == text;
}

/// <summary>
/// Exec control protocol v3 root descriptor. <c>agent</c>: the agent workspace;
/// <c>worktree</c>: a coding conversation's worktree in build or plan mode; <c>project</c>
/// (git runner only): project setup and maintenance with the project directory writable.
/// Wire form (camelCase JSON): <c>{"kind","agentId","projectId","conversationId","mode"}</c>
/// with absent members null.
/// </summary>
internal sealed record ExecRootDescriptor(
    string Kind,
    Guid AgentId,
    Guid? ProjectId = null,
    Guid? ConversationId = null,
    string? Mode = null)
{
    /// <summary>
    /// Whose execution environment this root lives in. Server-side only and not on the wire (non-public, so
    /// never serialized): the runtime mounts exactly one owner at <c>/workspaces</c> and has no use for it.
    /// </summary>
    internal Guid OwnerUserId { get; init; }

    /// <summary>
    /// A passive read: use this owner's runtime only if it is already running, and report <see cref="OwnerRuntimeUnavailableException.Stopped"/>
    /// otherwise. Polling and background reads set this, so they never start a Pod (spec 13.2).
    /// </summary>
    internal bool RunningOnly { get; init; }

    internal ExecRootDescriptor IfRunning() => this with { RunningOnly = true };

    internal const string AgentKind = "agent";
    internal const string WorktreeKind = "worktree";
    internal const string ProjectKind = "project";
    internal const string BuildMode = "build";
    internal const string PlanMode = "plan";

    internal static ExecRootDescriptor Agent(Guid ownerUserId, Guid agentId) =>
        new(AgentKind, agentId) { OwnerUserId = ownerUserId };

    internal static ExecRootDescriptor Worktree(Guid ownerUserId, Guid agentId, Guid projectId, Guid conversationId, CodingMode mode) =>
        new(WorktreeKind, agentId, projectId, conversationId, mode == CodingMode.Plan ? PlanMode : BuildMode) { OwnerUserId = ownerUserId };

    internal static ExecRootDescriptor Project(Guid ownerUserId, Guid agentId, Guid projectId) =>
        new(ProjectKind, agentId, projectId) { OwnerUserId = ownerUserId };

    /// <summary>Strict boundary validation; the execution runtime never trusts the server's shape.</summary>
    internal static void Validate(ExecRootDescriptor? root, bool allowAgent, bool allowWorktree, bool allowProject)
    {
        if (root is null) throw new ArgumentException("Execution root descriptor is required.");
        if (root.AgentId == Guid.Empty) throw new ArgumentException("Execution root agent ID is required.");
        var valid = root.Kind switch
        {
            AgentKind => allowAgent && root.ProjectId is null && root.ConversationId is null && root.Mode is null,
            WorktreeKind => allowWorktree && root.ProjectId is { } project && project != Guid.Empty
                            && root.ConversationId is { } conversation && conversation != Guid.Empty
                            && root.Mode is BuildMode or PlanMode,
            ProjectKind => allowProject && root.ProjectId is { } setup && setup != Guid.Empty
                           && root.ConversationId is null && root.Mode is null,
            _ => false
        };
        if (!valid)
            throw new ArgumentException("Execution root descriptor kind or fields are invalid for this operation.");
    }
}
