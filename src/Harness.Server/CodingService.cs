using System.Collections.Concurrent;
using System.Text;
using Npgsql;

/// <summary>A coding conversation's worktree with its build descriptor and server-side paths.</summary>
internal sealed record CodingWorktree(CodingBranch Branch, string ServerPath, string ServerAdministration)
{
    internal ExecRootDescriptor Root => Branch.BuildRoot;
    internal Guid ConversationId => Branch.ConversationId;
}

internal sealed record CodingRestoreOutcome(CodingRewind Rewind, CodingCheckpoint Checkpoint, int RestoredPaths, string? ResetTo);

internal sealed record CodingProjectCreated(CodingProject Project, ProjectImport.Result? Import, IReadOnlyList<string> OmittedFiles);

internal sealed record CodingConversationCreated(CodingBranch Branch, string? WorktreeError);

/// <summary>
/// One in-process lane per coding conversation: Harness git operations on a worktree are
/// serialized, and snapshot requests that queue behind an in-flight capture are coalesced into
/// the next capture (D3: one snapshot in flight per conversation; git runs share the foreground
/// slots). Entries exist only while used.
/// </summary>
internal sealed class CodingConversationGates
{
    private readonly Dictionary<Guid, Entry> _entries = [];

    internal sealed class Entry
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal int Users;
        internal long Requested;
        internal long CapturedThrough;
        internal CodingCheckpoint? Captured;
    }

    internal sealed class Lease(CodingConversationGates owner, Guid conversationId, Entry entry, long stamp) : IDisposable
    {
        private int _disposed;

        /// <summary>A capture that started after this request was made already covers it.</summary>
        internal bool Covered(out CodingCheckpoint? checkpoint)
        {
            checkpoint = entry.Captured;
            return entry.CapturedThrough >= stamp;
        }

        /// <summary>Records a capture that covers every request made before it started.</summary>
        internal void Captured(long through, CodingCheckpoint? checkpoint)
        {
            entry.CapturedThrough = through;
            entry.Captured = checkpoint;
        }

        internal long CurrentRequest => Interlocked.Read(ref entry.Requested);

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            entry.Gate.Release();
            owner.Release(conversationId, entry);
        }
    }

    internal async Task<Lease> EnterAsync(Guid conversationId, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(conversationId, out entry!)) _entries[conversationId] = entry = new();
            entry.Users++;
        }
        var stamp = Interlocked.Increment(ref entry.Requested);
        try
        {
            await entry.Gate.WaitAsync(cancellationToken);
        }
        catch
        {
            Release(conversationId, entry);
            throw;
        }
        return new(this, conversationId, entry, stamp);
    }

    private void Release(Guid conversationId, Entry entry)
    {
        lock (_entries)
        {
            if (--entry.Users == 0) _entries.Remove(conversationId);
        }
    }
}

/// <summary>
/// Coding projects (PHASE2-DESIGN D1–D3) on top of <see cref="CodingStore"/> and
/// <see cref="GitEngine"/>: project creation and import, per-conversation branches and
/// worktrees, snapshots, turn commits, restores/rewinds and redo, mode changes and the invariant
/// guard. Automatic work (snapshots, turn commits) never throws into a run: failures become
/// <c>coding_diagnostics</c> rows that the API and the conversation state stream show.
/// </summary>
internal sealed class CodingService(
    CodingStore store,
    GitEngine engine,
    WorkspaceSettings workspaces,
    CodingConversationGates gates,
    ILogger<CodingService> logger,
    ExecJobStore? execJobs = null,
    AssistantDeltaBroadcaster? broadcaster = null,
    UpstreamService? upstream = null)
{
    internal const int MaximumCountedProjects = 1024;

    // Per project: ahead/behind of each conversation branch against the default branch, keyed by
    // the exact commits they were counted at, so a rail read walks history only for moved branches.
    private readonly ConcurrentDictionary<Guid, BranchCounts> _branchCounts = new();

    private sealed record BranchCounts(string Main, IReadOnlyDictionary<string, (string Tip, int Ahead, int Behind)> Branches);

    internal CodingStore Store => store;
    internal GitEngine Engine => engine;

    /// <summary>The project descriptor for Harness reads of a project's repository (the files API, branch counts).</summary>
    internal static ExecRootDescriptor ProjectRoot(CodingProject project) =>
        ExecRootDescriptor.Project(project.DefaultAgentId ?? project.Id, project.Id);

    internal string ProjectPath(Guid projectId) =>
        Path.Combine(workspaces.RootPath, ExecutionRootLayout.ProjectsDirectory, projectId.ToString("D"));

    internal CodingWorktree Worktree(CodingBranch branch)
    {
        var project = ProjectPath(branch.ProjectId);
        return new(branch,
            Path.Combine(project, ExecutionRootLayout.WorktreesDirectory, branch.ConversationId.ToString("D")),
            Path.Combine(project, ExecutionRootLayout.RepositoryDirectory, ExecutionRootLayout.WorktreesDirectory,
                branch.ConversationId.ToString("D")));
    }

    // Projects -------------------------------------------------------------------------------------

    /// <summary>
    /// Creates an empty project, one imported by copy (<paramref name="importAgentId"/>), or one
    /// cloned from GitHub (<paramref name="cloneUrl"/>): the bare repository is initialized in the
    /// sidecar, the upstream service fetches the default branch and saves the upstream, then HEAD
    /// and the project's default branch and main commit follow the repository's default branch.
    /// </summary>
    internal async Task<CodingProjectCreated> CreateProjectAsync(Guid ownerUserId, string name, string defaultBranch,
        Guid? defaultAgentId, Guid? defaultProviderId, string? defaultModel, Guid? importAgentId, string? importPath,
        CancellationToken cancellationToken, string? cloneUrl = null, string? cloneToken = null)
    {
        if (cloneUrl is not null && importAgentId is not null)
            throw new ArgumentException("A project is either imported from a workspace or cloned from GitHub, not both.");
        if (cloneUrl is not null && upstream is null)
            throw new InvalidOperationException("Cloning from GitHub is unavailable in this server.");
        var setupAgent = importAgentId ?? defaultAgentId ?? await AnyAgentAsync(ownerUserId, cancellationToken)
            ?? throw new CodingConflictException("Create an agent before creating a coding project.");
        var project = await Store.InsertProjectAsync(ownerUserId, name, defaultBranch, defaultAgentId, defaultProviderId,
            defaultModel, cancellationToken);
        var root = ExecRootDescriptor.Project(setupAgent, project.Id);
        try
        {
            await engine.InitializeRepositoryAsync(root, defaultBranch, cancellationToken);
            WriteRepositoryExclude(project.Id);
            string main;
            ProjectImport.Result? imported = null;
            IReadOnlyList<string> omitted = [];
            if (cloneUrl is not null)
            {
                var cloned = await upstream!.CloneProjectAsync(ownerUserId, project.Id, cloneUrl, cloneToken, cancellationToken);
                if (!CodingSchema.IsValidDefaultBranch(cloned.DefaultBranch))
                    throw new ArgumentException(
                        $"The repository's default branch '{TextBounds.BoundDiagnostic(cloned.DefaultBranch, 100)}' is not a simple branch name Harness supports as a project's default branch.");
                var head = await engine.RunAsync(root, ["symbolic-ref", "HEAD", $"refs/heads/{cloned.DefaultBranch}"], token: cancellationToken);
                if (head.Status != "succeeded") throw new GitOperationException("The cloned repository's HEAD could not be set.");
                await Store.SetDefaultBranchAsync(project.Id, cloned.DefaultBranch, cancellationToken);
                main = cloned.HeadCommit;
            }
            else if (importAgentId is { } agent)
            {
                var importId = Guid.NewGuid();
                await engine.AddOrphanWorktreeAsync(root, importId, defaultBranch, cancellationToken);
                try
                {
                    var importTree = Path.Combine(ProjectPath(project.Id), ExecutionRootLayout.WorktreesDirectory, importId.ToString("D"));
                    imported = ProjectImport.Copy(workspaces.RootPath, agent, importPath ?? ".", importTree, cancellationToken);
                    var worktreeRoot = ExecRootDescriptor.Worktree(agent, project.Id, importId, CodingMode.Build);
                    var (commit, tree) = await engine.CommitImportAsync(worktreeRoot, importTree, defaultBranch,
                        $"Import {(importPath is null or "." ? "the agent workspace" : importPath)} into {name}", cancellationToken);
                    main = commit;
                    omitted = tree.OmittedFiles;
                }
                finally
                {
                    await engine.RemoveWorktreeAsync(root, importId, CancellationToken.None);
                }
            }
            else
                main = await engine.CreateInitialCommitAsync(root, defaultBranch, $"Initialize {name}", cancellationToken);
            await Store.CompleteProjectAsync(project.Id, main, cancellationToken);
            return new((await Store.GetProjectAsync(ownerUserId, project.Id, cancellationToken))!, imported, omitted);
        }
        catch (Exception failure)
        {
            await DiscardProjectAsync(ownerUserId, project.Id, failure);
            throw;
        }
    }

    // A project whose setup failed is removed with its directory; the caller reports the error.
    private async Task DiscardProjectAsync(Guid ownerUserId, Guid projectId, Exception failure)
    {
        try
        {
            await Store.DeleteProjectRowsAsync(ownerUserId, projectId, CancellationToken.None);
            DeleteProjectDirectory(projectId);
        }
        catch (Exception cleanup)
        {
            logger.LogError(new AggregateException(failure, cleanup),
                "Project {ProjectId} setup failed and its partial state could not be removed", projectId);
        }
    }

    internal void DeleteProjectDirectory(Guid projectId)
    {
        using var root = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.RootPath, []);
        using var projects = root.TryOpenExistingDirectory(ExecutionRootLayout.ProjectsDirectory);
        projects?.DeleteTree(projectId.ToString("D"));
    }

    // D1.4/D3: runtime directories are repository-excluded, versioned .harness content is not.
    private void WriteRepositoryExclude(Guid projectId)
    {
        using var info = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.RootPath,
            [.. ExecutionRootLayout.ProjectSegments(projectId), ExecutionRootLayout.RepositoryDirectory]);
        using var directory = info.EnsureDirectory("info", "repository info");
        var temporary = $".exclude-{Guid.NewGuid():N}";
        using (var stream = directory.CreateNewFile(temporary))
        {
            stream.Write(Encoding.UTF8.GetBytes(
                "# Harness runtime directories (not project content)\n" + string.Join('\n', GitEngine.ExcludedRuntimePatterns) + "\n"));
            stream.Flush(flushToDisk: true);
        }
        directory.Publish(temporary, "exclude", overwrite: true);
    }

    private async Task<Guid?> AnyAgentAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT id FROM agents WHERE owner_user_id = @owner ORDER BY name, id LIMIT 1;", connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid agent ? agent : null;
    }

    internal async Task<bool> DeleteProjectAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        if (!await Store.DeleteProjectRowsAsync(ownerUserId, projectId, cancellationToken)) return false;
        DeleteProjectDirectory(projectId);
        return true;
    }

    /// <summary>
    /// Renames a local-only project's default branch (<c>git branch -m</c> in the bare repository,
    /// which also moves HEAD, the reflog and any worktree pointing at it). Refused while the project
    /// has a GitHub upstream (local main is then the upstream's mirror, and its fetch refspec and
    /// pull-request base name it) or while any of its conversations has active work. The project
    /// row and every conversation row of the project stay locked (the lock turn admission takes)
    /// from the check through the rename, so no turn starts against a half-renamed branch.
    /// </summary>
    internal async Task<CodingProject> RenameDefaultBranchAsync(Guid ownerUserId, Guid projectId, long expectedRevision,
        string newName, CancellationToken cancellationToken)
    {
        if (!CodingSchema.IsValidDefaultBranch(newName))
            throw new ArgumentException("defaultBranch must be a simple branch name (letters, digits, '.', '_' and '-', at most 63 characters).");
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        string current;
        await using (var command = new NpgsqlCommand($"""
            SELECT p.default_branch, p.revision, p.state, EXISTS(SELECT 1 FROM project_upstreams u WHERE u.project_id = p.id)
            FROM projects p WHERE p.id = @project AND p.owner_user_id = @owner FOR UPDATE;
            SELECT c.id FROM conversations c JOIN coding_conversations cc ON cc.conversation_id = c.id
            WHERE cc.project_id = @project ORDER BY c.id FOR UPDATE OF c;
            SELECT EXISTS(SELECT 1 FROM coding_conversations active WHERE active.project_id = @project
                AND ({CodingStore.ActiveWorkSql("active.conversation_id")}));
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("project", projectId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new KeyNotFoundException("The project was not found.");
            current = reader.GetString(0);
            if (reader.GetInt64(1) != expectedRevision)
                throw new CodingConflictException("The project changed since it was read; reload it and retry.");
            if (reader.GetString(2) != "ready") throw new CodingConflictException("The project is still being created.");
            if (reader.GetBoolean(3))
                throw new CodingConflictException(
                    $"This project's {current} mirrors its GitHub upstream's default branch, so it cannot be renamed here. Rename the branch on GitHub, or remove the upstream first.");
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) { }
            await reader.NextResultAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            if (reader.GetBoolean(0))
                throw new CodingConflictException(
                    "Cannot rename the default branch while a conversation of this project has an active or queued turn, a running background command or an unsettled subagent; stop or wait for them first.");
        }
        if (current == newName) return (await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken))!;
        await using (var update = new NpgsqlCommand("""
            UPDATE projects SET default_branch = @branch, revision = revision + 1, updated_at = clock_timestamp() WHERE id = @project;
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("project", projectId);
            update.Parameters.AddWithValue("branch", newName);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        var project = (await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken))!;
        var root = ProjectRoot(project);
        var renamed = await engine.RunAsync(root, ["branch", "-m", current, newName], token: cancellationToken);
        if (renamed.Status != "succeeded")
            throw new GitOperationException($"The default branch could not be renamed: {TextBounds.BoundDiagnostic(Encoding.UTF8.GetString(renamed.Stderr).Trim(), 400)}");
        try
        {
            await transaction.CommitAsync(cancellationToken);
        }
        catch (Exception failure)
        {
            // The row still names the old branch: put the ref back, or report both failures.
            var restored = await engine.RunAsync(root, ["branch", "-m", newName, current], token: CancellationToken.None);
            if (restored.Status != "succeeded")
                throw new AggregateException(
                    $"The rename of {current} to {newName} could not be recorded, and the branch could not be renamed back; rename it back with git.",
                    failure);
            throw;
        }
        foreach (var branch in await Store.ListBranchesAsync(projectId, includeRetired: false, cancellationToken))
            if (branch.ConversationExists) Notify(ownerUserId, branch.ConversationId);
        return (await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken))!;
    }

    // Conversations and worktrees --------------------------------------------------------------------

    internal async Task<CodingConversationCreated> CreateConversationAsync(Guid ownerUserId, CodingProject project, Guid? agentId,
        string title, Guid? forkFromCheckpointId, CancellationToken cancellationToken)
    {
        if (project.State != "ready") throw new CodingConflictException("The project is still being created.");
        var agent = agentId ?? project.DefaultAgentId
            ?? throw new ArgumentException("agent_id is required: the project has no default agent.");
        string start;
        if (forkFromCheckpointId is { } fork)
        {
            var checkpoint = await Store.GetProjectCheckpointAsync(ownerUserId, project.Id, fork, cancellationToken)
                             ?? throw new KeyNotFoundException("The fork checkpoint was not found in this project.");
            start = checkpoint.CommitSha;
        }
        else
            start = await engine.ResolveAsync(ExecRootDescriptor.Project(agent, project.Id), $"refs/heads/{project.DefaultBranch}",
                        cancellationToken)
                    ?? throw new InvalidOperationException($"The project's {project.DefaultBranch} branch is missing.");
        var branch = await Store.InsertConversationAsync(ownerUserId, project, agent, title, start, forkFromCheckpointId,
            cancellationToken);
        try
        {
            branch = await EnsureWorktreeAsync(branch, cancellationToken);
            return new(branch, null);
        }
        catch (Exception failure) when (failure is GitOperationException or InvalidOperationException or IOException)
        {
            return new((await Store.GetBranchAsync(ownerUserId, branch.ConversationId, cancellationToken))!, failure.Message);
        }
    }

    /// <summary>
    /// Creates a pending worktree (conversation creation, or lazily before the first run).
    /// Failures are recorded on the branch and as a diagnostic, then propagate: no command may
    /// run in a coding conversation without its worktree.
    /// </summary>
    internal async Task<CodingBranch> EnsureWorktreeAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        if (branch.WorktreeState == "present") return branch;
        if (branch.WorktreeState == "removed")
            throw new InvalidOperationException("This conversation's worktree was removed; it can no longer run commands.");
        using var lease = await gates.EnterAsync(branch.ConversationId, cancellationToken);
        var current = await Store.GetBranchAsync(branch.ConversationId, cancellationToken) ?? branch;
        if (current.WorktreeState == "present") return current;
        try
        {
            var worktree = Worktree(current);
            if (!Directory.Exists(worktree.ServerAdministration))
                await engine.AddWorktreeAsync(current.ProjectRoot, current.ConversationId, current.BranchName, current.BaseCommit,
                    cancellationToken);
            var tree = await engine.TreeOfAsync(current.BuildRoot, current.BaseCommit, cancellationToken);
            if (await Store.LatestCheckpointAsync(current.ConversationId, cancellationToken) is null)
            {
                var id = Guid.NewGuid();
                var reference = GitEngine.CheckpointRef(current.ConversationId, id);
                await engine.CreateRefAsync(current.BuildRoot, reference, current.BaseCommit, cancellationToken);
                await Store.InsertCheckpointAsync(new(id, current.ConversationId, CodingCheckpointKind.Base, null, null, reference,
                    current.BaseCommit, tree, "Branch created", 0, 0, 0, []), cancellationToken);
            }
            await Store.SetWorktreeStateAsync(current.ConversationId, "present", null, cancellationToken);
            await Store.ResolveDiagnosticsAsync(current.ProjectId, current.ConversationId, ["worktree_unavailable"], null,
                cancellationToken);
            return (await Store.GetBranchAsync(current.ConversationId, cancellationToken))!;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            await Store.SetWorktreeStateAsync(current.ConversationId, "pending", failure.Message, CancellationToken.None);
            await DiagnoseAsync(current, null, "worktree_unavailable", "creation_failed",
                "The conversation's worktree could not be created: " + failure.Message);
            throw new InvalidOperationException(
                "This coding conversation's worktree could not be created, so nothing was run: " + failure.Message, failure);
        }
    }

    // Snapshots and turn commits -------------------------------------------------------------------

    /// <summary>
    /// D1.7 snapshot after a completed tool group that could change files. Coalesced per
    /// conversation; returns the recorded checkpoint, or null when nothing changed or the
    /// capture failed (recorded as a diagnostic, never thrown).
    /// </summary>
    internal async Task<CodingCheckpoint?> SnapshotAsync(CodingWorktree worktree, Guid ownerUserId, Guid runId, int? runSequence,
        CancellationToken cancellationToken)
    {
        try
        {
            using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
            if (lease.Covered(out var covered)) return covered;
            var through = lease.CurrentRequest;
            var checkpoint = await SnapshotLockedAsync(worktree, ownerUserId, runId, runSequence, cancellationToken);
            lease.Captured(through, checkpoint);
            return checkpoint;
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await DiagnoseAsync(worktree.Branch, runId, "snapshot_failed", "capture_failed",
                "A tool-group checkpoint could not be recorded: " + failure.Message);
            return null;
        }
    }

    private async Task<CodingCheckpoint?> SnapshotLockedAsync(CodingWorktree worktree, Guid ownerUserId, Guid runId,
        int? runSequence, CancellationToken cancellationToken)
    {
        var tree = await engine.CaptureTreeAsync(worktree.Root, worktree.ServerPath, cancellationToken);
        await ReportOmittedAsync(worktree.Branch, runId, tree);
        var latest = await Store.LatestCheckpointAsync(worktree.ConversationId, cancellationToken);
        if (latest is not null && latest.TreeSha == tree.TreeSha)
        {
            await Store.ResolveDiagnosticsAsync(worktree.Branch.ProjectId, worktree.ConversationId, ["snapshot_failed"], null,
                cancellationToken);
            return null;
        }
        var parent = latest?.CommitSha ?? await engine.HeadAsync(worktree.Root, cancellationToken);
        var number = await Store.CountCheckpointsAsync(worktree.ConversationId, runId, CodingCheckpointKind.Snapshot,
            cancellationToken) + 1;
        var stats = await engine.DiffStatsAsync(worktree.Root, latest?.TreeSha ?? await engine.TreeOfAsync(worktree.Root, parent,
            cancellationToken), tree.TreeSha, cancellationToken);
        var commit = await engine.CommitTreeAsync(worktree.Root, tree.TreeSha, [parent],
            $"Harness snapshot {number} of run {runId:D}\n\nHarness-Conversation: {worktree.ConversationId:D}\nHarness-Run: {runId:D}",
            engine.HarnessIdentity(), cancellationToken);
        var reference = GitEngine.SnapshotRef(worktree.ConversationId, runId, number);
        await engine.CreateRefAsync(worktree.Root, reference, commit, cancellationToken);
        var checkpoint = await Store.InsertCheckpointAsync(new(Guid.NewGuid(), worktree.ConversationId, CodingCheckpointKind.Snapshot,
            runId, runSequence, reference, commit, tree.TreeSha, null, stats.FilesChanged, stats.Insertions, stats.Deletions,
            tree.OmittedFiles.Take(GitEngine.MaximumOmittedReported).ToArray()), cancellationToken);
        await Store.ResolveDiagnosticsAsync(worktree.Branch.ProjectId, worktree.ConversationId, ["snapshot_failed"], null,
            cancellationToken);
        Notify(ownerUserId, worktree.ConversationId);
        return checkpoint;
    }

    /// <summary>
    /// D1.6/D1.8: commits the turn's changes to the conversation branch when the run settles.
    /// Skipped (with a diagnostic) when the worktree is not on its branch or a sync is in
    /// progress. Never throws except for cancellation.
    /// </summary>
    internal async Task<CodingCheckpoint?> CommitTurnAsync(CodingWorktree worktree, Guid ownerUserId, Guid runId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
            var branch = await Store.GetBranchAsync(worktree.ConversationId, cancellationToken) ?? worktree.Branch;
            if (branch.SyncOperation is not null)
            {
                await DiagnoseAsync(branch, runId, "turn_commit_failed", "sync_in_progress",
                    $"The turn was not committed because a {branch.SyncOperation} by git_sync is still in progress; continue or abort it.");
                return null;
            }
            var head = await engine.CurrentBranchAsync(worktree.Root, cancellationToken);
            if (head != $"refs/heads/{branch.BranchName}")
            {
                await DiagnoseAsync(branch, runId, "turn_commit_failed", "not_on_branch",
                    $"The turn was not committed because the worktree is not on {branch.BranchName}.");
                return null;
            }
            var tree = await engine.CaptureTreeAsync(worktree.Root, worktree.ServerPath, cancellationToken);
            await ReportOmittedAsync(branch, runId, tree);
            var tip = await engine.HeadAsync(worktree.Root, cancellationToken);
            var tipTree = await engine.TreeOfAsync(worktree.Root, tip, cancellationToken);
            if (tipTree == tree.TreeSha)
            {
                await Store.ResolveDiagnosticsAsync(branch.ProjectId, branch.ConversationId, ["turn_commit_failed"], null, cancellationToken);
                return null;
            }
            var (agentName, request) = await TurnTextAsync(runId, cancellationToken);
            var stats = await engine.DiffStatsAsync(worktree.Root, tipTree, tree.TreeSha, cancellationToken);
            var id = Guid.NewGuid();
            var message = TurnCommitMessage(agentName, request, stats, runId, branch.ConversationId, id, tree.OmittedFiles.Count);
            var commit = await engine.CommitTreeAsync(worktree.Root, tree.TreeSha, [tip], message,
                engine.AgentIdentity(agentName, branch.AgentId), cancellationToken);
            await engine.MoveRefAsync(worktree.Root, $"refs/heads/{branch.BranchName}", commit, tip, cancellationToken);
            await engine.ResetIndexAsync(worktree.Root, cancellationToken);
            var reference = GitEngine.CheckpointRef(branch.ConversationId, id);
            await engine.CreateRefAsync(worktree.Root, reference, commit, cancellationToken);
            var checkpoint = await Store.InsertCheckpointAsync(new(id, branch.ConversationId, CodingCheckpointKind.Turn, runId, null,
                reference, commit, tree.TreeSha, TextBounds.BoundDiagnostic(FirstLine(request), CodingSchema.MaximumCheckpointLabelLength),
                stats.FilesChanged, stats.Insertions, stats.Deletions,
                tree.OmittedFiles.Take(GitEngine.MaximumOmittedReported).ToArray()), cancellationToken);
            await Store.ResolveDiagnosticsAsync(branch.ProjectId, branch.ConversationId, ["turn_commit_failed"], null, cancellationToken);
            Notify(ownerUserId, branch.ConversationId);
            return checkpoint;
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await DiagnoseAsync(worktree.Branch, runId, "turn_commit_failed", "commit_failed",
                "The turn's changes were not committed: " + failure.Message);
            return null;
        }
    }

    internal static string FirstLine(string text)
    {
        var line = text.Replace("\r", "").Split('\n').Select(part => part.Trim()).FirstOrDefault(part => part.Length > 0) ?? "";
        return line.Length == 0 ? "Turn changes" : line;
    }

    /// <summary>D1.6 deterministic message: subject, file stats, run/conversation IDs and the checkpoint trailer.</summary>
    internal static string TurnCommitMessage(string agentName, string request, GitDiffStats stats, Guid runId, Guid conversationId,
        Guid checkpointId, int omitted)
    {
        var line = FirstLine(request);
        var prefix = GitEngine.IdentityName(agentName) + ": ";
        var subject = prefix + line;
        if (subject.Length > 72) subject = subject[..72].TrimEnd();
        var body = new StringBuilder(subject).Append("\n\n")
            .Append($"{stats.FilesChanged} file(s) changed, {stats.Insertions} insertion(s), {stats.Deletions} deletion(s).\n");
        if (omitted > 0) body.Append($"{omitted} untracked file(s) above 5 MiB were left out.\n");
        body.Append($"\nHarness-Run: {runId:D}\nHarness-Conversation: {conversationId:D}\nHarness-Checkpoint: {checkpointId:D}\n");
        return body.ToString();
    }

    private async Task<(string AgentName, string Request)> TurnTextAsync(Guid runId, CancellationToken cancellationToken)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT a.name, COALESCE((SELECT m.content FROM messages m WHERE m.run_id = r.id AND m.run_sequence = 0
                AND m.role = 'user' LIMIT 1), '')
            FROM runs r JOIN conversations c ON c.id = r.conversation_id JOIN agents a ON a.id = c.agent_id
            WHERE r.id = @run;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? (reader.GetString(0), reader.GetString(1)) : ("Agent", "");
    }

    /// <summary>A named milestone commit on the branch (git_checkpoint save).</summary>
    internal async Task<CodingCheckpoint?> SaveMilestoneAsync(CodingWorktree worktree, Guid runId, int? runSequence, string message,
        string agentName, CancellationToken cancellationToken)
    {
        using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
        var branch = await Store.GetBranchAsync(worktree.ConversationId, cancellationToken) ?? worktree.Branch;
        if (branch.SyncOperation is not null)
            throw new CodingConflictException("A git_sync is in progress; continue or abort it before saving a milestone.");
        if (await engine.CurrentBranchAsync(worktree.Root, cancellationToken) != $"refs/heads/{branch.BranchName}")
            throw new CodingConflictException($"The worktree is not on {branch.BranchName}; run `git switch {branch.BranchName}` first.");
        var tree = await engine.CaptureTreeAsync(worktree.Root, worktree.ServerPath, cancellationToken);
        var tip = await engine.HeadAsync(worktree.Root, cancellationToken);
        var tipTree = await engine.TreeOfAsync(worktree.Root, tip, cancellationToken);
        if (tipTree == tree.TreeSha) return null;
        var stats = await engine.DiffStatsAsync(worktree.Root, tipTree, tree.TreeSha, cancellationToken);
        var id = Guid.NewGuid();
        var commit = await engine.CommitTreeAsync(worktree.Root, tree.TreeSha, [tip],
            $"{message}\n\nHarness-Run: {runId:D}\nHarness-Conversation: {branch.ConversationId:D}\nHarness-Checkpoint: {id:D}",
            engine.AgentIdentity(agentName, branch.AgentId), cancellationToken);
        await engine.MoveRefAsync(worktree.Root, $"refs/heads/{branch.BranchName}", commit, tip, cancellationToken);
        await engine.ResetIndexAsync(worktree.Root, cancellationToken);
        var reference = GitEngine.CheckpointRef(branch.ConversationId, id);
        await engine.CreateRefAsync(worktree.Root, reference, commit, cancellationToken);
        return await Store.InsertCheckpointAsync(new(id, branch.ConversationId, CodingCheckpointKind.Milestone, runId, runSequence,
            reference, commit, tree.TreeSha, message, stats.FilesChanged, stats.Insertions, stats.Deletions,
            tree.OmittedFiles.Take(GitEngine.MaximumOmittedReported).ToArray()), cancellationToken);
    }

    // Restore, rewind and redo ---------------------------------------------------------------------

    /// <summary>
    /// GAP-REPORT §4.2: restores files to <paramref name="checkpoint"/>, touching only files that
    /// differ from it (so files this conversation did not change stay untouched, and untracked
    /// large or ignored files are never removed). A safety ref of the current state is recorded
    /// first; a whole-conversation restore that crosses a branch commit resets the branch to the
    /// newest branch commit at or before the checkpoint, keeping the old tip under the safety ref.
    /// With <paramref name="paths"/> only those paths are restored and the branch never moves.
    /// </summary>
    internal async Task<CodingRestoreOutcome> RestoreAsync(CodingWorktree worktree, CodingCheckpoint? checkpoint,
        IReadOnlyList<string>? paths, string scope, string origin, CancellationToken cancellationToken,
        NpgsqlConnection? lockedConnection = null, NpgsqlTransaction? lockedTransaction = null)
    {
        using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
        var branch = await Store.GetBranchAsync(worktree.ConversationId, cancellationToken) ?? worktree.Branch;
        if (branch.SyncOperation is not null)
            throw new CodingConflictException("A git_sync is in progress; continue or abort it before restoring files.");
        var root = worktree.Root;
        var tip = await engine.HeadAsync(root, cancellationToken);
        var latest = await Store.LatestCheckpointAsync(branch.ConversationId, cancellationToken);
        var source = checkpoint ?? latest ?? throw new InvalidOperationException("The conversation has no checkpoint.");
        if (checkpoint is null && paths is null) throw new ArgumentException("A whole restore needs a checkpoint.");
        var sourceCommit = checkpoint?.CommitSha ?? tip;
        if (await engine.ResolveAsync(root, sourceCommit + "^{commit}", cancellationToken) is null)
            throw new CodingConflictException("That checkpoint's commit is no longer available (retention removed it).");
        var current = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
        var rewindId = Guid.NewGuid();
        var safetyBase = GitEngine.SafetyRef(branch.ConversationId, rewindId);
        var safetyCommit = await engine.CommitTreeAsync(root, current.TreeSha, [latest?.CommitSha ?? tip],
            $"Harness safety point before restoring checkpoint {source.Sequence}\n\nHarness-Conversation: {branch.ConversationId:D}",
            engine.HarnessIdentity(), cancellationToken);
        await engine.CreateRefAsync(root, safetyBase + "/files", safetyCommit, cancellationToken);
        await engine.CreateRefAsync(root, safetyBase + "/tip", tip, cancellationToken);
        var relative = paths?.Select(path => GitTools.RelativePath(path, worktree.ServerPath)
                                             ?? throw new ArgumentException($"Path '{TextBounds.BoundDiagnostic(path, 200)}' is outside the worktree."))
            .Distinct(StringComparer.Ordinal).ToArray();
        var sourceTree = checkpoint?.TreeSha ?? await engine.TreeOfAsync(root, tip, cancellationToken);
        var changed = await engine.ChangedPathsAsync(root, sourceTree, current.TreeSha,
            relative?.Where(path => path != ".").ToArray() is { Length: > 0 } filtered ? filtered : null, cancellationToken);
        await engine.RestorePathsAsync(root, sourceCommit, changed, cancellationToken);
        string? resetTo = null;
        if (checkpoint is not null && relative is null)
        {
            foreach (var candidate in await Store.BranchCheckpointsThroughAsync(branch.ConversationId, checkpoint.Sequence, 50,
                         cancellationToken))
            {
                if (!await engine.IsAncestorAsync(root, candidate.CommitSha, tip, cancellationToken)) continue;
                if (candidate.CommitSha != tip)
                {
                    await engine.MoveRefAsync(root, $"refs/heads/{branch.BranchName}", candidate.CommitSha, tip, cancellationToken);
                    await engine.ResetIndexAsync(root, cancellationToken);
                    resetTo = candidate.CommitSha;
                }
                break;
            }
        }
        var rewind = await Store.InsertRewindAsync(branch.ConversationId, source, scope, origin, safetyBase, safetyCommit, tip,
            resetTo, changed.Count, cancellationToken, lockedConnection, lockedTransaction);
        if (lockedTransaction is null) Notify(branch.OwnerUserId, branch.ConversationId);
        return new(rewind, source, changed.Count, resetTo);
    }

    /// <summary>
    /// User rewind (API, /undo). Runs under the conversation row lock that turn admission holds
    /// while applying pending rewinds, refused while the conversation has active work (D1.9), and
    /// validated so that the next admission can apply it.
    /// </summary>
    internal async Task<CodingRestoreOutcome> RewindAsync(Guid ownerUserId, Guid conversationId, Guid checkpointId, string scope,
        CancellationToken cancellationToken)
    {
        var branch = await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken);
        var checkpoint = await Store.GetCheckpointAsync(conversationId, checkpointId, cancellationToken)
                         ?? throw new KeyNotFoundException("Checkpoint was not found in this conversation.");
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await CodingStore.LockIdleConversationAsync(connection, transaction, ownerUserId, conversationId, "rewind", cancellationToken);
        if (scope == "files_and_conversation"
            && await CodingStore.ConversationRewindRefusalAsync(connection, transaction, conversationId, checkpoint, cancellationToken)
                is { } refusal)
            throw new ArgumentException(refusal);
        var outcome = await RestoreAsync(Worktree(branch), checkpoint, null, scope, "user", cancellationToken, connection, transaction);
        await transaction.CommitAsync(cancellationToken);
        Notify(ownerUserId, conversationId);
        return outcome;
    }

    /// <summary>
    /// Redoes the newest redoable user rewind (files back to its safety point, branch back to its
    /// old tip) and cancels it, under the same conversation lock as rewind creation.
    /// </summary>
    internal async Task<CodingRewind> RedoAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        var branch = await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken);
        var worktree = Worktree(branch);
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await CodingStore.LockIdleConversationAsync(connection, transaction, ownerUserId, conversationId, "redo", cancellationToken);
        using var lease = await gates.EnterAsync(conversationId, cancellationToken);
        var rewind = await Store.RedoableRewindAsync(conversationId, cancellationToken, connection, transaction)
                     ?? throw new CodingConflictException("There is no rewind to redo (a new turn started, or it was already redone).");
        var root = worktree.Root;
        if (rewind.ResetTip is { } reset)
        {
            var tip = await engine.HeadAsync(root, cancellationToken);
            if (tip != reset)
                throw new CodingConflictException("The branch moved since the rewind, so redo cannot restore it safely.");
            await engine.MoveRefAsync(root, $"refs/heads/{branch.BranchName}", rewind.PreviousTip, reset, cancellationToken);
            await engine.ResetIndexAsync(root, cancellationToken);
        }
        var current = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
        var safetyTree = await engine.TreeOfAsync(root, rewind.SafetyCommit, cancellationToken);
        var changed = await engine.ChangedPathsAsync(root, safetyTree, current.TreeSha, null, cancellationToken);
        await engine.RestorePathsAsync(root, rewind.SafetyCommit, changed, cancellationToken);
        if (!await CodingStore.MarkRedoneAsync(connection, transaction, rewind.Id, cancellationToken))
            throw new CodingConflictException("The rewind changed state while it was being redone.");
        await transaction.CommitAsync(cancellationToken);
        Notify(ownerUserId, conversationId);
        return rewind with { State = "redone" };
    }

    /// <summary>
    /// /undo: undoes the newest committed turn, rewinding files and conversation to the turn
    /// commit before it (files only when only the branch creation precedes it).
    /// </summary>
    internal async Task<CodingRestoreOutcome> UndoAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken);
        var recent = await Store.ListCheckpointsAsync(conversationId, 500, null, cancellationToken);
        var turns = recent.Where(checkpoint => checkpoint.Kind == CodingCheckpointKind.Turn).ToArray();
        if (turns.Length == 0) throw new CodingConflictException("Nothing to undo: no turn has committed changes yet.");
        var target = turns.Length > 1 ? turns[1]
            : recent.LastOrDefault(checkpoint => checkpoint.Kind == CodingCheckpointKind.Base)
              ?? throw new CodingConflictException("The branch-creation checkpoint is no longer listed; rewind from the checkpoints list instead.");
        return await RewindAsync(ownerUserId, conversationId, target.Id,
            target.Kind == CodingCheckpointKind.Base ? "files" : "files_and_conversation", cancellationToken);
    }

    // Mode -----------------------------------------------------------------------------------------

    /// <summary>
    /// D1.5 mode switch. Refused while a turn is active. Switching to plan with running background
    /// jobs requires <paramref name="cancelRunning"/>: their sandbox cannot be narrowed, so they are
    /// cancelled and the switch proceeds.
    /// </summary>
    internal async Task<(CodingMode Mode, long Revision)> SetModeAsync(Guid ownerUserId, Guid conversationId, CodingMode mode,
        long? expectedRevision, bool cancelRunning, CancellationToken cancellationToken)
    {
        var (current, revision, running) = await Store.SetModeAsync(ownerUserId, conversationId, mode, expectedRevision,
            allowRunningJobs: false, cancellationToken);
        if (running.Count == 0)
        {
            Notify(ownerUserId, conversationId);
            return (current, revision);
        }
        if (!cancelRunning)
            throw new CodingRunningJobsException(running);
        var jobs = execJobs ?? throw new InvalidOperationException("Background job cancellation is unavailable.");
        foreach (var job in running) await jobs.CancelAsync(ownerUserId, conversationId, job, cancellationToken);
        var (changed, changedRevision, _) = await Store.SetModeAsync(ownerUserId, conversationId, mode, revision,
            allowRunningJobs: true, cancellationToken);
        Notify(ownerUserId, conversationId);
        return (changed, changedRevision);
    }

    /// <summary>
    /// The branch tip when it moved since it was last handed to the upstream push queue, and
    /// whether the move rewrote history (the old tip is no longer an ancestor).
    /// </summary>
    internal async Task<(string Tip, bool Rewritten)?> UnnotifiedTipAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        var tip = await engine.ResolveAsync(branch.BuildRoot, $"refs/heads/{branch.BranchName}", cancellationToken);
        var notified = await Store.NotifiedTipAsync(branch.ConversationId, cancellationToken);
        if (tip is null || tip == notified) return null;
        var rewritten = notified is not null && (await engine.ResolveAsync(branch.BuildRoot, notified + "^{commit}", cancellationToken) is null
                                                 || !await engine.IsAncestorAsync(branch.BuildRoot, notified, tip, cancellationToken));
        return (tip, rewritten);
    }

    // Inspection and sync ---------------------------------------------------------------------------

    /// <summary>
    /// Ahead/behind of every conversation branch (by full ref name) against the default branch tip.
    /// One ref listing reads the current tips (agents may move their branch with git at any time);
    /// only branches whose tip or base moved since the last count are walked, in one bounded call.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, (int Ahead, int Behind)>> BranchAheadBehindAsync(CodingProject project,
        CancellationToken cancellationToken)
    {
        var root = ProjectRoot(project);
        var tips = await engine.BranchTipsAsync(root, project.DefaultBranch, cancellationToken);
        if (!tips.TryGetValue($"refs/heads/{project.DefaultBranch}", out var main))
            throw new GitOperationException($"The project's {project.DefaultBranch} branch is missing.");
        _branchCounts.TryGetValue(project.Id, out var cached);
        var counts = new Dictionary<string, (string Tip, int Ahead, int Behind)>(StringComparer.Ordinal);
        var moved = new List<string>();
        foreach (var (name, tip) in tips)
        {
            if (!name.StartsWith("refs/heads/harness/", StringComparison.Ordinal)) continue;
            if (cached?.Main == main && cached.Branches.TryGetValue(name, out var known) && known.Tip == tip) counts[name] = known;
            else moved.Add(name);
        }
        if (moved.Count > 0)
            foreach (var (name, value) in await engine.AheadBehindAsync(root, main, moved, cancellationToken)) counts[name] = value;
        // Bounded: a server with more projects than the bound recounts instead of growing.
        if (_branchCounts.Count >= MaximumCountedProjects && !_branchCounts.ContainsKey(project.Id)) _branchCounts.Clear();
        _branchCounts[project.Id] = new(main, counts);
        return counts.ToDictionary(entry => entry.Key, entry => (entry.Value.Ahead, entry.Value.Behind), StringComparer.Ordinal);
    }

    /// <summary>The worktree as a tree (private index), serialized with the conversation's other git work.</summary>
    internal async Task<GitWorktreeTree> CaptureAsync(CodingWorktree worktree, CancellationToken cancellationToken)
    {
        using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
        return await engine.CaptureTreeAsync(worktree.Root, worktree.ServerPath, cancellationToken);
    }

    internal async Task<string> MergeBaseAsync(CodingWorktree worktree, CancellationToken cancellationToken)
    {
        var result = await engine.RunAsync(worktree.Root, ["merge-base", $"refs/heads/{worktree.Branch.DefaultBranch}", "HEAD"],
            token: cancellationToken);
        return result.Status == "succeeded" ? Encoding.UTF8.GetString(result.Stdout).Trim()
            : throw new GitOperationException($"This branch shares no history with {worktree.Branch.DefaultBranch}.");
    }

    /// <summary>
    /// git_sync (GAP-REPORT §4.4): brings the default branch into the conversation branch, keeping
    /// conflict state in <c>coding_conversations.sync_operation</c> until continue/abort settles it.
    /// A completed sync is recorded as a branch-commit checkpoint.
    /// </summary>
    internal async Task<GitSyncOutcome> SyncAsync(CodingWorktree worktree, string action, string? strategy, Guid runId,
        int? runSequence, string agentName, CancellationToken cancellationToken)
    {
        using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
        var branch = await Store.GetBranchAsync(worktree.ConversationId, cancellationToken) ?? worktree.Branch;
        var root = worktree.Root;
        var identity = engine.AgentIdentity(agentName, branch.AgentId);
        GitSyncOutcome outcome;
        bool merge;
        switch (action)
        {
            case "start":
                if (branch.SyncOperation is not null)
                    throw new CodingConflictException($"A {branch.SyncOperation} is already in progress; use continue or abort.");
                if (await engine.CurrentBranchAsync(root, cancellationToken) != $"refs/heads/{branch.BranchName}")
                    throw new CodingConflictException($"The worktree is not on {branch.BranchName}; run `git switch {branch.BranchName}` first.");
                var tree = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
                if (tree.TreeSha != await engine.TreeOfAsync(root, await engine.HeadAsync(root, cancellationToken), cancellationToken))
                    throw new CodingConflictException(
                        "There are uncommitted changes. Save them first with git_checkpoint action=save (and a message), then start the sync.");
                merge = strategy == "merge";
                outcome = await engine.StartSyncAsync(root, worktree.ServerAdministration, branch.DefaultBranch, merge,
                    branch.BranchName, identity, cancellationToken);
                if (outcome.Status == "conflicts")
                    await Store.SetSyncOperationAsync(branch.ConversationId, merge ? "merge" : "rebase", cancellationToken);
                break;
            case "continue":
                merge = branch.SyncOperation == "merge";
                if (branch.SyncOperation is null)
                    throw new CodingConflictException("No git_sync is in progress; use start.");
                outcome = await engine.ContinueSyncAsync(root, worktree.ServerAdministration, merge, identity, cancellationToken);
                break;
            default:
                merge = branch.SyncOperation == "merge";
                if (branch.SyncOperation is null) return new("aborted", [], "No git_sync was in progress.");
                await engine.AbortSyncAsync(root, worktree.ServerAdministration, merge, cancellationToken);
                await Store.SetSyncOperationAsync(branch.ConversationId, null, cancellationToken);
                Notify(branch.OwnerUserId, branch.ConversationId);
                return new("aborted", [], "The sync was aborted; the branch is as it was before start.");
        }
        if (outcome.Status == "completed")
        {
            await Store.SetSyncOperationAsync(branch.ConversationId, null, cancellationToken);
            await engine.ResetIndexAsync(root, cancellationToken);
            var head = await engine.HeadAsync(root, cancellationToken);
            var id = Guid.NewGuid();
            var reference = GitEngine.CheckpointRef(branch.ConversationId, id);
            await engine.CreateRefAsync(root, reference, head, cancellationToken);
            await Store.InsertCheckpointAsync(new(id, branch.ConversationId, CodingCheckpointKind.Sync, runId, runSequence, reference,
                head, await engine.TreeOfAsync(root, head, cancellationToken), $"Synced with {branch.DefaultBranch}", 0, 0, 0, []),
                cancellationToken);
            outcome = outcome with { Message = $"{branch.BranchName} now contains {branch.DefaultBranch}." };
        }
        Notify(branch.OwnerUserId, branch.ConversationId);
        return outcome;
    }

    internal async Task<string> AgentNameAsync(Guid agentId, CancellationToken cancellationToken)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT name FROM agents WHERE id = @id;", connection);
        command.Parameters.AddWithValue("id", agentId);
        return await command.ExecuteScalarAsync(cancellationToken) as string ?? "Agent";
    }

    // Guard and helpers ------------------------------------------------------------------------------

    internal async Task<IReadOnlyList<GitInvariantViolation>> CheckInvariantsAsync(CodingWorktree worktree,
        CancellationToken cancellationToken)
    {
        var branch = await Store.GetBranchAsync(worktree.ConversationId, cancellationToken) ?? worktree.Branch;
        var project = await MainCommitAsync(branch.ProjectId, cancellationToken);
        return await engine.CheckInvariantsAsync(worktree.Root, worktree.ServerAdministration, branch.BranchName,
            branch.DefaultBranch, project, branch.SyncOperation, cancellationToken);
    }

    /// <summary>Runs the guard and records/resolves its diagnostics; returns the violations (never throws).</summary>
    internal async Task<IReadOnlyList<GitInvariantViolation>> GuardAsync(CodingWorktree worktree, Guid? runId,
        CancellationToken cancellationToken)
    {
        try
        {
            var violations = await CheckInvariantsAsync(worktree, cancellationToken);
            foreach (var violation in violations)
                await DiagnoseAsync(worktree.Branch, runId, "invariant_violation", violation.Code, violation.Message);
            await Store.ResolveDiagnosticsAsync(worktree.Branch.ProjectId, worktree.ConversationId, ["invariant_violation"],
                violations.Select(violation => violation.Code).ToArray(), cancellationToken);
            return violations;
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "Coding invariant check failed for conversation {ConversationId}", worktree.ConversationId);
            return [];
        }
    }

    internal async Task<string?> MainCommitAsync(Guid projectId, CancellationToken cancellationToken)
    {
        await using var connection = await Store.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT main_commit FROM projects WHERE id = @id;", connection);
        command.Parameters.AddWithValue("id", projectId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    internal async Task<CodingBranch> RequireLiveBranchAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        var branch = await Store.GetBranchAsync(ownerUserId, conversationId, cancellationToken);
        if (branch is null || !branch.ConversationExists) throw new KeyNotFoundException("Coding conversation was not found.");
        if (branch.WorktreeState != "present")
            branch = await EnsureWorktreeAsync(branch, cancellationToken);
        return branch;
    }

    private async Task ReportOmittedAsync(CodingBranch branch, Guid runId, GitWorktreeTree tree)
    {
        if (tree.OmittedFiles.Count == 0 && !tree.ListingTruncated)
        {
            await Store.ResolveDiagnosticsAsync(branch.ProjectId, branch.ConversationId, ["large_files_omitted"], null,
                CancellationToken.None);
            return;
        }
        if (tree.OmittedFiles.Count > 0)
            await DiagnoseAsync(branch, runId, "large_files_omitted", "untracked_over_limit",
                $"{tree.OmittedFiles.Count} untracked file(s) above 5 MiB are left out of checkpoints and commits: " +
                string.Join(", ", tree.OmittedFiles.Take(10)) + (tree.OmittedFiles.Count > 10 ? ", ..." : "") +
                ". Add them to .gitignore, or commit them deliberately with git.");
        if (tree.ListingTruncated)
            await DiagnoseAsync(branch, runId, "large_files_omitted", "listing_truncated",
                "The untracked-file listing exceeded its bound, so large-file omission may be incomplete; ignore generated directories in .gitignore.");
    }

    internal async Task DiagnoseAsync(CodingBranch branch, Guid? runId, string kind, string code, string message)
    {
        try
        {
            await Store.RecordDiagnosticAsync(branch.OwnerUserId, branch.ProjectId, branch.ConversationId, runId, kind, code, message,
                CancellationToken.None);
            Notify(branch.OwnerUserId, branch.ConversationId);
        }
        catch (Exception failure)
        {
            if (logger.IsEnabled(LogLevel.Error))
                logger.LogError(failure, "Coding diagnostic {Kind}/{Code} for conversation {ConversationId} could not be recorded: {Message}",
                    kind, code, branch.ConversationId, message);
        }
    }

    private void Notify(Guid ownerUserId, Guid conversationId) =>
        broadcaster?.NotifyDurableStateChanged(ownerUserId, conversationId);

}

internal sealed class CodingRunningJobsException(IReadOnlyList<Guid> jobs) : Exception(
    "Background commands of this conversation are still running with write access; switching to Plan mode needs them cancelled. " +
    "Retry with cancel_running: true to cancel them and switch.")
{
    internal IReadOnlyList<Guid> Jobs { get; } = jobs;
}
