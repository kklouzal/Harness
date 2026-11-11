using Npgsql;

/// <summary>
/// What the agent editor shows about the instruction files of an agent's workspace root: the file a run of an
/// ordinary conversation would be given now and the file a subagent member would be given, each as
/// <see cref="ProjectInstructions.ReadAsync"/> reads it (same names, order, confinement, bound and refusals), so the
/// view cannot disagree with a run. Passive: the server reads its own mount of the workspace store; nothing is
/// created or repaired and no execution runtime is contacted or started. A coding conversation runs in its
/// project's worktree and reads the files there, which this view does not cover.
/// </summary>
internal static class AgentInstructionFiles
{
    /// <summary>
    /// One file. <c>Conversations</c>/<c>Members</c>: who receives it. Exactly one of <c>Content</c> (the delivered
    /// text, at most <see cref="ProjectInstructions.MaximumContentBytes"/>) and <c>Problem</c> (why a run is told the
    /// file was not delivered) is set; the sizes and time are null with a problem.
    /// </summary>
    internal sealed record FileView(string Name, bool Conversations, bool Members, long? SizeBytes, long? OmittedBytes,
        DateTimeOffset? ModifiedAt, string? Content, string? Problem);

    /// <summary><c>Available</c> false: the workspace store cannot be read now, and <c>Files</c> is empty for that reason only.</summary>
    internal sealed record View(bool Available, string WorkspacePath, int DeliveryLimitBytes, IReadOnlyList<FileView> Files);

    internal static void MapAgentInstructionFiles(this WebApplication app) =>
        app.MapGet("/api/agents/{agentId:guid}/instruction-files", async (Guid agentId, IConfiguration configuration,
            ExecutionRootResolver roots, CurrentIdentity identity, CancellationToken token) =>
        {
            var connectionString = configuration.GetConnectionString("Postgres")
                ?? throw new InvalidOperationException("Connection string 'Postgres' is not configured.");
            return await ReadAsync(connectionString, roots, identity.User.Id, agentId, token) is { } view
                ? Results.Ok(view)
                : Results.NotFound(new { error = "Agent not found." });
        });

    /// <summary>Null when the owner has no such agent.</summary>
    internal static async Task<View?> ReadAsync(string connectionString, ExecutionRootResolver roots, Guid owner, Guid agentId,
        CancellationToken token)
    {
        await using (var ownerDb = await OwnerDb.ScopeAsync(connectionString, owner, token))
        await using (var exists = new NpgsqlCommand("SELECT 1 FROM agents WHERE id=@agent AND owner_user_id=@owner", ownerDb.Connection))
        {
            exists.Parameters.AddWithValue("agent", agentId);
            exists.Parameters.AddWithValue("owner", owner);
            if (await exists.ExecuteScalarAsync(token) is null) return null;
        }
        var root = roots.Agent(owner, agentId);
        // Without its marker the store is not mounted here: an absent file would be indistinguishable from an unread one.
        if (!File.Exists(Path.Combine(roots.Workspaces.ManagedRootPath, WorkspaceSettings.BackingMarkerName)))
            return new(false, root.ExecPath, ProjectInstructions.MaximumContentBytes, []);
        // A workspace that no run has created yet reads as no file, which is what its first run would find.
        var conversations = await ProjectInstructions.ReadAsync(root.ServerPath, ".", token, modifiedTime: true);
        var members = await ProjectInstructions.ReadAsync(root.ServerPath, ".", token, member: true, modifiedTime: true);
        var files = new List<FileView>(2);
        if (conversations is not null)
            files.Add(Describe(conversations, conversations: true, members: members?.Path == conversations.Path));
        if (members is not null && members.Path != conversations?.Path)
            files.Add(Describe(members, conversations: false, members: true));
        return new(true, root.ExecPath, ProjectInstructions.MaximumContentBytes, files);
    }

    private static FileView Describe(ProjectInstructions.Source source, bool conversations, bool members) =>
        source.Problem is null
            ? new(source.Path, conversations, members, source.SizeBytes, source.OmittedBytes, source.ModifiedAt, source.Content, null)
            : new(source.Path, conversations, members, null, null, null, null, source.Problem);
}
