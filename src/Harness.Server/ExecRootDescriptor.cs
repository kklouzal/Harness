/// <summary>
/// Exec control protocol v3 root descriptor (PHASE2-DESIGN D2), copied verbatim from the
/// execution-roots slice so the language-server endpoints take the same wire shape
/// (<c>{"kind","agentId","projectId","conversationId","mode"}</c>). When that slice is integrated
/// its definition in ExecutionRoots.cs replaces this file, and LanguageServerEndpoints.ResolveRoot
/// switches to ExecSandboxRoots.Prepare for worktree roots.
/// </summary>
internal sealed record ExecRootDescriptor(
    string Kind,
    Guid AgentId,
    Guid? ProjectId = null,
    Guid? ConversationId = null,
    string? Mode = null)
{
    internal const string AgentKind = "agent";
    internal const string WorktreeKind = "worktree";
    internal const string ProjectKind = "project";
    internal const string BuildMode = "build";
    internal const string PlanMode = "plan";

    internal static ExecRootDescriptor Agent(Guid agentId) => new(AgentKind, agentId);

    /// <summary>Strict boundary validation; the sidecar never trusts the server's shape.</summary>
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
