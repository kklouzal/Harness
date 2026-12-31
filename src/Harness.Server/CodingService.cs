using System.Collections.Concurrent;
using System.Text;
using Harness.Storage;
using Npgsql;

/// <summary>A coding conversation's worktree with its build descriptor and server-side paths.</summary>
internal sealed record CodingWorktree(CodingBranch Branch, string ServerPath, string ServerAdministration)
{
    /// <summary>A passive read: its git runs only in an environment already running (<see cref="ExecRootDescriptor.IfRunning"/>).</summary>
    internal bool Passive { get; init; }
    internal ExecRootDescriptor Root => Passive ? Branch.BuildRoot.IfRunning() : Branch.BuildRoot;
    internal Guid ConversationId => Branch.ConversationId;
}

/// <summary>The live worktree against a commit: stats, bounded patch text and the untracked files left out.</summary>
internal sealed record CodingWorktreeDiff(GitDiffStats Stats, string Text, bool Truncated, IReadOnlyList<string> OmittedFiles);

internal sealed record CodingRestoreOutcome(CodingRewind Rewind, CodingCheckpoint Checkpoint, int RestoredPaths, string? ResetTo);

/// <summary>An edited turn was not admitted and the files it restored could not be put back.</summary>
internal sealed class CodingEditRestoreKeptException(int checkpointSequence, bool rewindKept, string safetyRef, Exception cause)
    : Exception($"The edited message was not sent, and the files restored to checkpoint {checkpointSequence} could not be put back. " +
        (rewindKept
            ? "The rewind stays pending: redo it to return the files, or send a message to keep it."
            : $"The previous files and branch tip are kept under {safetyRef}/files and {safetyRef}/tip."), cause);

/// <summary>
/// The conversation's worktree is gone (merged or abandoned branch: <see cref="Code"/> is
/// <see cref="RemovedCode"/>) or could not be created (no code): a state conflict (HTTP 409), not a
/// server fault. It stays an <see cref="InvalidOperationException"/> for the callers that treat a
/// missing worktree as a refused run or attachment.
/// </summary>
internal sealed class CodingWorktreeUnavailableException(string message, Exception? cause = null, string? code = null)
    : InvalidOperationException(message, cause)
{
    internal const string RemovedCode = "worktree_removed";

    internal const string RemovedMessage =
        "This conversation's worktree was removed (its branch was merged or abandoned), so it can no longer run turns or " +
        "commands or change files; its checkpoints stay readable. Start a new conversation, or fork one from a checkpoint.";

    internal string? Code { get; } = code;

    internal static CodingWorktreeUnavailableException Removed() => new(RemovedMessage, code: RemovedCode);
}

/// <summary><c>Conversation</c>: the chat that moved into the project (<see cref="ProjectFromConversation"/>), or null.</summary>
internal sealed record CodingProjectCreated(CodingProject Project, ProjectImport.Result? Import, IReadOnlyList<string> OmittedFiles,
    CodingConversationCreated? Conversation = null);

internal sealed record CodingConversationCreated(CodingBranch Branch, string? WorktreeError);

/// <summary>A claimed edit-and-resend: where the files return to, and the conversation's claim.</summary>
internal sealed record CodingEditClaim(Guid RestorePoint, Guid Claim);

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
internal sealed partial class CodingService(
    CodingStore store,
    GitEngine engine,
    WorkspaceSettings workspaces,
    CodingConversationGates gates,
    ILogger<CodingService> logger,
    ExecJobStore? execJobs = null,
    AssistantDeltaBroadcaster? broadcaster = null,
    UpstreamService? upstream = null,
    ProjectStorage? projectStorage = null,
    ProjectStorageCredentialStore? storageCredentials = null,
    CodingTerminalService? terminals = null,
    RunExecutionSettlement? settlement = null,
    ConversationWakeSignal? wakes = null)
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
        ExecRootDescriptor.Project(project.OwnerUserId, project.DefaultAgentId ?? project.Id, project.Id);

    internal string ProjectPath(Guid ownerUserId, Guid projectId) =>
        Path.Combine(workspaces.OwnerRoot(ownerUserId), ExecutionRootLayout.ProjectsDirectory, projectId.ToString("D"));

    internal CodingWorktree Worktree(CodingBranch branch)
    {
        var project = ProjectPath(branch.OwnerUserId, branch.ProjectId);
        return new(branch,
            Path.Combine(project, ExecutionRootLayout.WorktreesDirectory, branch.ConversationId.ToString("D")),
            Path.Combine(project, ExecutionRootLayout.RepositoryDirectory, ExecutionRootLayout.WorktreesDirectory,
                branch.ConversationId.ToString("D")));
    }

    // Projects -------------------------------------------------------------------------------------

    // Appends the language packs' default ignores to an imported tree's .gitignore through the
    // confined, revision-checked file write (the copy may already contain one).
    private static async Task AppendGitIgnoreAsync(string tree, string addition, CancellationToken cancellationToken)
    {
        var existing = LanguagePackText.ReadConfined(tree, ".gitignore", 1 << 20, "imported .gitignore");
        if (existing.Exists && existing.Text is null)
            throw new ArgumentException($"The imported .gitignore could not be extended: {existing.Problem}.");
        var current = existing.Text ?? "";
        var lines = current.Split('\n').Select(line => line.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal);
        var missing = addition.Split('\n').Where(line => line.Length > 0 && (line.StartsWith('#') || !lines.Contains(line))).ToArray();
        if (missing.All(line => line.StartsWith('#'))) return;
        var text = current + (current.Length > 0 && !current.EndsWith('\n') ? "\n" : "") + string.Join('\n', missing) + "\n";
        var sha = existing.Text is null ? null
            : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(existing.Text))).ToLowerInvariant();
        var written = await FileTools.CreateAsync(new FileTools.CreateFileArguments(".gitignore", text, sha), tree, cancellationToken);
        if (written.Outcome != "success")
            throw new ArgumentException($"The imported .gitignore could not be extended: {written.Error}");
    }

    /// <summary>
    /// Creates an empty project, one imported by copy (<paramref name="importAgentId"/>), or one
    /// cloned from GitHub (<paramref name="cloneUrl"/>): the bare repository is initialized in the
    /// owner's execution container, the upstream service fetches the default branch and saves the upstream, then HEAD
    /// and the project's default branch and main commit follow the repository's default branch.
    /// An import copies the directory <paramref name="importPath"/> or, with <paramref name="importPaths"/>
    /// (<see cref="ProjectImport.NormalizeSourcePaths"/>), those files and folders in place; none is an empty project.
    /// <paramref name="moveConversationId"/> imports from that conversation's agent and moves the conversation into the
    /// project (<see cref="ProjectFromConversation"/>).
    /// </summary>
    internal async Task<CodingProjectCreated> CreateProjectAsync(Guid ownerUserId, string name, string defaultBranch,
        Guid? defaultAgentId, Guid? defaultProviderId, string? defaultModel, Guid? importAgentId, string? importPath,
        CancellationToken cancellationToken, string? cloneUrl = null, string? cloneToken = null,
        RemoteStorageSettings? storage = null, SmbCredential? storageCredential = null,
        ProjectLanguageSettings? language = null, string? gitIgnoreAddition = null, IReadOnlyList<string>? importPaths = null,
        Guid? moveConversationId = null)
    {
        if (!string.IsNullOrEmpty(gitIgnoreAddition) && cloneUrl is not null)
            throw new ArgumentException("Default ignores apply to new and imported projects; a cloned history is not rewritten.");
        if (cloneUrl is not null && importAgentId is not null)
            throw new ArgumentException("A project is either imported from a workspace or cloned from GitHub, not both.");
        if (cloneUrl is not null && upstream is null)
            throw new InvalidOperationException("Cloning from GitHub is unavailable in this server.");
        if (storage is not null)
        {
            if (projectStorage is null || storageCredentials is null)
                throw new InvalidOperationException("Remote project storage is unavailable in this server.");
            // Field-level errors before anything is created (the helper re-validates the same grammar).
            RemoteStorageValidation.Validate(storage, storageCredential, projectStorage.DeniedNetworks, projectStorage.NodeAddresses);
        }
        ProjectFromConversation.Conversation? moving = null;
        if (moveConversationId is { } moved)
        {
            moving = await ProjectFromConversation.RequireMovableAsync(Store, ownerUserId, moved, cancellationToken);
            if (importAgentId is { } named && named != moving.AgentId)
                throw new ArgumentException("import.agentId is not the agent of import.conversationId.");
            importAgentId = moving.AgentId;
        }
        // The import copies <workspaces>/<agent id>: only an agent of this owner may be the source.
        if (importAgentId is { } source && !await OwnsAgentAsync(ownerUserId, source, cancellationToken))
            throw new KeyNotFoundException("The import agent was not found.");
        var setupAgent = importAgentId ?? defaultAgentId ?? await AnyAgentAsync(ownerUserId, cancellationToken)
            ?? throw new CodingConflictException("Create an agent before creating a coding project.");
        var project = await Store.InsertProjectAsync(ownerUserId, name, defaultBranch, defaultAgentId, defaultProviderId,
            defaultModel, cancellationToken, storage);
        var root = ExecRootDescriptor.Project(ownerUserId, setupAgent, project.Id);
        ProjectImport.Result? imported = null;
        IReadOnlyList<string> omitted = [];
        try
        {
            workspaces.EnsureOwner(ownerUserId);
            GitCompatibilityReport? compatibility = null;
            if (storage is not null)
                compatibility = await PrepareRemoteStorageAsync(ownerUserId, project.Id, storage, storageCredential, cancellationToken);
            if (language is not null) await Store.SetLanguageSettingsAsync(ownerUserId, project.Id, language, cancellationToken);
            await engine.InitializeRepositoryAsync(root, defaultBranch, cancellationToken);
            if (compatibility is not null) await engine.ApplyStorageConfigAsync(root, compatibility.GitConfig, cancellationToken);
            WriteRepositoryExclude(workspaces.OwnerRoot(ownerUserId), project.Id);
            string main;
            if (cloneUrl is not null)
            {
                var cloned = await upstream!.CloneProjectAsync(ownerUserId, project.Id, cloneUrl, cloneToken, cancellationToken);
                // CloneProjectAsync refused a default branch outside the project rules before it fetched anything.
                var head = await engine.RunAsync(root, ["symbolic-ref", "HEAD", $"refs/heads/{cloned.DefaultBranch}"], token: cancellationToken);
                if (head.Status != "succeeded") throw new GitOperationException("The cloned repository's HEAD could not be set.");
                await Store.SetDefaultBranchAsync(ownerUserId, project.Id, cloned.DefaultBranch, cancellationToken);
                main = cloned.HeadCommit;
            }
            else if (importAgentId is { } agent && importPaths is not { Count: 0 })
            {
                var importId = Guid.NewGuid();
                await engine.AddOrphanWorktreeAsync(root, importId, defaultBranch, cancellationToken);
                try
                {
                    var importTree = Path.Combine(ProjectPath(ownerUserId, project.Id), ExecutionRootLayout.WorktreesDirectory, importId.ToString("D"));
                    imported = importPaths is null
                        ? ProjectImport.Copy(workspaces.OwnerRoot(ownerUserId), agent, importPath ?? ".", importTree, cancellationToken)
                        : ProjectImport.CopyPaths(workspaces.OwnerRoot(ownerUserId), agent, importPaths, importTree, cancellationToken);
                    if (!string.IsNullOrEmpty(gitIgnoreAddition))
                        await AppendGitIgnoreAsync(importTree, gitIgnoreAddition, cancellationToken);
                    var worktreeRoot = ExecRootDescriptor.Worktree(ownerUserId, agent, project.Id, importId, CodingMode.Build);
                    var (commit, tree) = await engine.CommitImportAsync(worktreeRoot, importTree, defaultBranch,
                        $"Import {ImportSource(importPath, importPaths)} into {name}", cancellationToken);
                    main = commit;
                    omitted = tree.OmittedFiles;
                }
                finally
                {
                    await engine.RemoveWorktreeAsync(root, importId, CancellationToken.None);
                }
            }
            else
                main = await engine.CreateInitialCommitAsync(root, defaultBranch, $"Initialize {name}", cancellationToken,
                    string.IsNullOrEmpty(gitIgnoreAddition) ? null : Encoding.UTF8.GetBytes(gitIgnoreAddition));
            await Store.CompleteProjectAsync(ownerUserId, project.Id, main, cancellationToken, moving,
                importPaths is null && importPath != "." ? importPath : null);
        }
        catch (Exception failure)
        {
            await DiscardProjectAsync(ownerUserId, project.Id, failure);
            throw;
        }
        var conversation = moving is null ? null : await WithWorktreeAsync(
            (await Store.GetBranchAsync(ownerUserId, moving.Id, cancellationToken))!, cancellationToken);
        return new((await Store.GetProjectAsync(ownerUserId, project.Id, cancellationToken))!, imported, omitted, conversation);
    }

    private static string ImportSource(string? path, IReadOnlyList<string>? paths) => paths switch
    {
        [var only] => only,
        { } several => $"{several.Count} files and folders of the agent workspace",
        null => path is null or "." ? "the agent workspace" : path
    };

    /// <summary>
    /// Remote project setup (docs/remote-storage.md), before any git: store the SMB credential,
    /// mount the share (only within the owner's approved roots, which the project row's insertion
    /// already checked), require an empty share directory, so Harness never adopts or overwrites
    /// existing files and the probe never writes into someone's content, then probe git
    /// compatibility as the workspace user (a refusal stops the creation with its reason).
    /// Returns the report whose git config the repository then uses.
    /// The report is recorded only after the emptiness check: a recorded report on a project that is
    /// still <c>creating</c> is the proof that what its layout names on the share is Harness's own
    /// (<see cref="RemoveCreatedShareContentAsync"/>).
    /// </summary>
    private async Task<GitCompatibilityReport> PrepareRemoteStorageAsync(Guid ownerUserId, Guid projectId, RemoteStorageSettings storage,
        SmbCredential? credential, CancellationToken cancellationToken)
    {
        if (credential is not null)
            await storageCredentials!.UpdateAsync(projectId,
                new("replace", credential.Username, credential.Password, credential.Domain), cancellationToken);
        await projectStorage!.EnsureMountedAsync(ownerUserId, projectId, storage, cancellationToken);
        using (var directory = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(ownerUserId),
                   ExecutionRootLayout.ProjectSegments(projectId)))
        {
            var existing = directory.EnumerateEntryNames().Take(3).ToArray();
            if (existing.Length > 0)
                throw new CodingConflictException(
                    $"The share directory is not empty ({string.Join(", ", existing.Select(entry => TextBounds.BoundDiagnostic(entry, 80)))}); " +
                    "create the project on an empty export, share or subdirectory. Harness never adopts or overwrites existing files.");
        }
        var report = await projectStorage.CheckGitCompatibilityAsync(ownerUserId, projectId, cancellationToken);
        if (!report.Supported)
            throw new CodingConflictException($"The share cannot hold a git project: {report.RefusalReason}");
        await Store.SetStorageCompatibilityAsync(ownerUserId, projectId, report, cancellationToken);
        return report;
    }

    // A project whose setup failed is removed like an interrupted creation
    // (DiscardUnfinishedCreationAsync): its directory, or what it created on its share; the caller
    // reports the error. When that cannot finish now (the share is unreachable or does not
    // unmount), the project stays `creating` and the maintenance pass completes the discard later.
    private async Task DiscardProjectAsync(Guid ownerUserId, Guid projectId, Exception failure)
    {
        try { await DiscardUnfinishedCreationAsync(ownerUserId, projectId, CancellationToken.None); }
        catch (Exception cleanup)
        {
            logger.LogError(new AggregateException(failure, cleanup),
                "Project {ProjectId} setup failed and its partial state could not be removed yet; coding maintenance retries", projectId);
        }
    }

    /// <summary>
    /// Removes what an unfinished creation of a remote project put on its share: exactly the
    /// entries of the project layout (<see cref="ExecutionRootLayout.ProjectEntries"/>), and only
    /// when the creation recorded its compatibility report, which it does after verifying the share
    /// empty (<see cref="PrepareRemoteStorageAsync"/>). A share that held content when the creation
    /// began never got that far, so it is never touched. The share is mounted first (with the stored
    /// SMB credential) when a restart left it unmounted; an unreachable share throws
    /// <see cref="ProjectStorageOfflineException"/>.
    /// </summary>
    private async Task RemoveCreatedShareContentAsync(CodingProject project, CancellationToken cancellationToken)
    {
        await projectStorage!.EnsureMountedAsync(project.OwnerUserId, project.Id, project.Storage!, cancellationToken);
        using var directory = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(project.OwnerUserId),
            ExecutionRootLayout.ProjectSegments(project.Id));
        foreach (var entry in ExecutionRootLayout.ProjectEntries) directory.DeleteTree(entry);
    }

    internal void DeleteProjectDirectory(Guid ownerUserId, Guid projectId)
    {
        // An owner whose tree was never created has no project directory to remove.
        if (!Directory.Exists(workspaces.OwnerRoot(ownerUserId))) return;
        using var root = WorkspaceFileSystem.OpenExistingDirectoryChain(workspaces.OwnerRoot(ownerUserId), []);
        using var projects = root.TryOpenExistingDirectory(ExecutionRootLayout.ProjectsDirectory);
        projects?.DeleteTree(projectId.ToString("D"));
    }

    /// <summary>
    /// Brings <c>repo.git/info/exclude</c> to <see cref="GitEngine.RepositoryExclude"/> before a run's captures, so a
    /// project created before the current list gets it too. The file is read first and replaced only when it differs.
    /// </summary>
    internal async Task EnsureRepositoryExcludeAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await engine.RequireProjectTreeAsync(ownerUserId, projectId, cancellationToken);
        WriteRepositoryExclude(workspaces.OwnerRoot(ownerUserId), projectId);
    }

    // D1.4/D3: runtime directories and the default excludes are repository-excluded, versioned .harness content is not.
    internal static void WriteRepositoryExclude(string ownerRoot, Guid projectId)
    {
        using var info = WorkspaceFileSystem.OpenExistingDirectoryChain(ownerRoot,
            [.. ExecutionRootLayout.ProjectSegments(projectId), ExecutionRootLayout.RepositoryDirectory]);
        using var directory = info.EnsureDirectory("info", "repository info");
        var content = Encoding.UTF8.GetBytes(GitEngine.RepositoryExclude);
        if (directory.Inspect("exclude") is { Kind: WorkspaceFileSystem.EntryKind.RegularFile } entry && entry.Size == content.Length)
        {
            var current = new byte[content.Length];
            using (var stream = directory.OpenFileForRead("exclude")) stream.ReadExactly(current);
            if (current.AsSpan().SequenceEqual(content)) return;
        }
        // repo.git/info is granted to no sandbox (only Harness-chosen git runs there), so a temporary beside the
        // destination cannot be substituted.
        var temporary = $".exclude-{Guid.NewGuid():N}";
        try
        {
            using (var stream = directory.CreateNewFile(temporary))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            directory.Replace(temporary, "exclude");
        }
        catch (Exception failure)
        {
            WorkspaceFileSystem.CleanupTemporaryFile(directory, temporary, failure);
            throw;
        }
    }

    private async Task<Guid?> AnyAgentAsync(Guid ownerUserId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "SELECT id FROM agents WHERE owner_user_id = @owner ORDER BY name, id LIMIT 1;", connection);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is Guid agent ? agent : null;
    }

    private async Task<bool> OwnsAgentAsync(Guid ownerUserId, Guid agentId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM agents WHERE id = @agent AND owner_user_id = @owner);", connection);
        command.Parameters.AddWithValue("agent", agentId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// Deletes a project. A local project's directory is removed. A remote project's share is
    /// unmounted first (refusing the deletion when that fails) and its content is left untouched:
    /// the repository on the user's share is the user's data. The SMB credential is deleted. A
    /// project whose creation never finished is the exception: what that creation put on the share
    /// is removed first (<see cref="RemoveCreatedShareContentAsync"/>); when its share cannot be
    /// mounted, the user's deletion still proceeds and that content stays (logged).
    /// </summary>
    internal async Task<bool> DeleteProjectAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken) =>
        await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken) is { } project
        && await DeleteProjectAsync(project, requireShareCleanup: false, cancellationToken);

    /// <summary>
    /// Discards a project whose creation failed or never finished (a restart during setup): its
    /// directory, or what the creation put on its share, then its rows and credential, as
    /// <see cref="DeleteProjectAsync(Guid, Guid, CancellationToken)"/>. Here the share content must
    /// go: an unreachable share throws and the project stays for a later attempt, so a retry on the
    /// same share never trips over a partial repository. False for an absent or ready project.
    /// </summary>
    internal async Task<bool> DiscardUnfinishedCreationAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken) =>
        await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken) is { State: "creating" } project
        && await DeleteProjectAsync(project, requireShareCleanup: true, cancellationToken);

    private async Task<bool> DeleteProjectAsync(CodingProject project, bool requireShareCleanup, CancellationToken cancellationToken)
    {
        var (ownerUserId, projectId) = (project.OwnerUserId, project.Id);
        if (!project.IsRemote)
        {
            if (!await Store.DeleteProjectRowsAsync(ownerUserId, projectId, cancellationToken)) return false;
            DeleteProjectDirectory(ownerUserId, projectId);
            return true;
        }
        // Never DeleteTree a mount point: it would walk into the share. The unmount runs inside the
        // locked row deletion after its blockers (bindings, conversations) are checked, so a refused
        // deletion leaves the project mounted and its credential in place.
        if (projectStorage is null || storageCredentials is null)
            throw new InvalidOperationException("Remote project storage is unavailable in this server.");
        if (project is { State: "creating", StorageCompatibility: not null })
            try { await RemoveCreatedShareContentAsync(project, cancellationToken); }
            catch (Exception unreachable) when (!requireShareCleanup
                                                && unreachable is ProjectStorageOfflineException or RemoteStorageValidationException)
            {
                logger.LogWarning(unreachable,
                    "Project {ProjectId}, whose creation never finished, is deleted with its partial repository left on the unreachable share",
                    projectId);
            }
        if (!await Store.DeleteProjectRowsAsync(ownerUserId, projectId, cancellationToken, UnmountAsync)) return false;
        // The rows are gone: a cancelled request must not leave the password file behind (local,
        // bounded work under the store's gate).
        await storageCredentials.RemoveAsync(projectId, CancellationToken.None);
        projectStorage.Forget(ownerUserId, projectId);
        return true;

        async Task UnmountAsync(CancellationToken token)
        {
            try { await projectStorage.UnmountAsync(ownerUserId, projectId, removeMountPoint: true, token); }
            catch (StorageHelperException failure)
            {
                throw new CodingConflictException(
                    $"The project's share could not be unmounted, so the project was not deleted: {failure.Message}");
            }
        }
    }

    /// <summary>
    /// Replaces or removes an SMB project's stored credential (write-only). The live mount keeps
    /// its session; an offline project is remounted with the new credential at once.
    /// </summary>
    internal async Task<SmbCredentialView> UpdateStorageCredentialAsync(CodingProject project, SmbCredentialUpdate update,
        CancellationToken cancellationToken)
    {
        await ValidateStorageCredentialUpdateAsync(project, update, cancellationToken);
        var view = await storageCredentials!.UpdateAsync(project.Id, update, cancellationToken);
        if (update.Action == "replace" && !await projectStorage!.IsAvailableAsync(project.OwnerUserId, project.Id, cancellationToken))
            try { await projectStorage.EnsureMountedAsync(project.OwnerUserId, project.Id, project.Storage!, cancellationToken); }
            catch (ProjectStorageOfflineException) { } // The status reports why; the credential is saved.
        return view;
    }

    /// <summary>
    /// The request-level checks of <see cref="UpdateStorageCredentialAsync"/>, without side effects,
    /// so the settings endpoint refuses an invalid credential before it saves anything else. A
    /// project outside its owner's approved remote roots takes no new credential (spec 12.3).
    /// </summary>
    internal async Task ValidateStorageCredentialUpdateAsync(CodingProject project, SmbCredentialUpdate update, CancellationToken cancellationToken)
    {
        if (project.Storage?.Kind != "smb" || projectStorage is null || storageCredentials is null)
            throw new ArgumentException("storageCredential applies only to a project on an SMB share.");
        if (update.Action == "remove")
            throw new ArgumentException("An SMB project needs its credential; replace it instead of removing it.");
        ProjectStorageCredentialStore.Validate(update);
        await projectStorage.RequireApprovedAsync(project.OwnerUserId, project.Storage, cancellationToken);
    }

    /// <summary>
    /// Deletes stored SMB credentials whose project row no longer exists (a crash between the row
    /// deletion and the file removal, or projects removed with their owner). A file is listed
    /// before the rows are read and every credential is written after its project row commits,
    /// so a project being created is never swept. Returns the number removed.
    /// </summary>
    internal async Task<int> RemoveOrphanedStorageCredentialsAsync(CancellationToken cancellationToken)
    {
        if (storageCredentials is null) return 0;
        var stored = storageCredentials.ListProjectIds();
        if (stored.Count == 0) return 0;
        var existing = new HashSet<Guid>();
        foreach (var owner in await AccountDirectory.AllOwnersAsync(Store.ConnectionString, cancellationToken))
        {
            await using var ownerDb = await Store.ScopeAsync(owner, cancellationToken);
            await using var command = new NpgsqlCommand("SELECT id FROM projects WHERE owner_user_id = @owner AND id = ANY(@ids);", ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("ids", stored.ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) existing.Add(reader.GetGuid(0));
        }
        var removed = 0;
        foreach (var projectId in stored.Where(id => !existing.Contains(id)))
        {
            await storageCredentials.RemoveAsync(projectId, cancellationToken);
            removed++;
        }
        return removed;
    }

    /// <summary>
    /// Removes local project directories whose project row is gone: a deletion commits the rows first, so a failed directory
    /// removal (<see cref="DeleteProjectDirectory"/>) or a crash between the two leaves one. Each owner's directories are
    /// listed before that owner's rows are read, and a project row commits before its directory is created, so a project
    /// being created is never swept. The caller runs it once per start, before requests can delete a project concurrently.
    /// It removes nothing when the backing store is absent (an absent row proves nothing about another disk), and never a
    /// directory with a mount at or beneath it (a share). Returns the number removed.
    /// </summary>
    internal async Task<int> RemoveOrphanedProjectDirectoriesAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(workspaces.ManagedRootPath, WorkspaceSettings.BackingMarkerName))) return 0;
        var removed = 0;
        foreach (var owner in await AccountDirectory.AllOwnersAsync(Store.ConnectionString, cancellationToken))
        {
            var projectsPath = Path.Combine(workspaces.OwnerRoot(owner), ExecutionRootLayout.ProjectsDirectory);
            if (!Directory.Exists(projectsPath)) continue;
            var listed = Directory.EnumerateDirectories(projectsPath)
                .Select(path => Guid.TryParseExact(Path.GetFileName(path), "D", out var id) && id.ToString("D") == Path.GetFileName(path) ? id : Guid.Empty)
                .Where(id => id != Guid.Empty).ToArray();
            if (listed.Length == 0) continue;
            var existing = new HashSet<Guid>();
            await using (var ownerDb = await Store.ScopeAsync(owner, cancellationToken))
            await using (var command = new NpgsqlCommand("SELECT id FROM projects WHERE owner_user_id = @owner AND id = ANY(@ids);", ownerDb.Connection))
            {
                command.Parameters.AddWithValue("owner", owner);
                command.Parameters.AddWithValue("ids", listed);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) existing.Add(reader.GetGuid(0));
            }
            var orphans = listed.Where(id => !existing.Contains(id)).ToArray();
            if (orphans.Length == 0) continue;
            var mountInfo = File.ReadLines("/proc/self/mountinfo").ToArray();
            foreach (var orphan in orphans)
            {
                if (WorkspaceFileSystem.MountPointsBeneath(ProjectPath(owner, orphan), mountInfo).Any())
                {
                    logger.LogWarning("The directory of deleted project {ProjectId} still holds a mount and is left in place", orphan);
                    continue;
                }
                DeleteProjectDirectory(owner, orphan);
                removed++;
            }
        }
        return removed;
    }

    /// <summary>
    /// Renames a local-only project's default branch (<c>git branch -m</c> in the bare repository,
    /// which also moves HEAD, the reflog and any worktree pointing at it). Refused while the project
    /// has a GitHub upstream (local main is then the upstream's mirror, and its fetch refspec and
    /// pull-request base name it), while any of its conversations has active work (a turn, background
    /// command, subagent or open terminal: <see cref="CodingStore.ActiveWorkSql"/>), or while its storage
    /// is offline. Under the project and conversation row locks (the lock turn and terminal admission
    /// take) the rename is checked and claimed; git then runs with no lock held. A turn admitted meanwhile
    /// waits for the project's git lane in <see cref="EnsureNotRenamingAsync"/>, and a terminal is
    /// refused by the mark, so nothing starts against a half-renamed branch.
    /// </summary>
    internal async Task<CodingProject> RenameDefaultBranchAsync(Guid ownerUserId, Guid projectId, long expectedRevision,
        string newName, CancellationToken cancellationToken)
    {
        if (!CodingSchema.IsValidDefaultBranch(newName))
            throw new ArgumentException($"defaultBranch must be {CodingSchema.DefaultBranchRule}.");
        await engine.RequireProjectTreeAsync(ownerUserId, projectId, cancellationToken);
        using var lane = await gates.EnterAsync(projectId, cancellationToken);
        string current;
        await using (var claim = await Store.BeginAsync(ownerUserId, cancellationToken))
        {
            var connection = claim.Connection;
            var transaction = claim.Transaction;
            await using (var command = new NpgsqlCommand($"""
                SELECT p.default_branch, p.revision, p.state, EXISTS(SELECT 1 FROM project_upstreams u WHERE u.project_id = p.id),
                       p.renaming_default_branch
                FROM projects p WHERE p.id = @project AND p.owner_user_id = @owner FOR UPDATE;
                SELECT c.id FROM conversations c JOIN coding_conversations cc ON cc.conversation_id = c.id
                WHERE cc.project_id = @project AND c.owner_user_id = @owner ORDER BY c.id FOR UPDATE OF c;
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
                if (!reader.IsDBNull(4))
                    throw new CodingConflictException("An interrupted rename of the default branch is still being settled; retry in a moment.");
                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) { }
                await reader.NextResultAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                if (reader.GetBoolean(0))
                    throw new CodingConflictException(
                        "Cannot rename the default branch while a conversation of this project has an active or queued turn, a running background command, an open terminal or an unsettled subagent; stop, close or wait for them first.");
            }
            if (current != newName)
            {
                await using var mark = new NpgsqlCommand(
                    "UPDATE projects SET renaming_default_branch = @branch WHERE id = @project AND owner_user_id = @owner;", connection, transaction);
                mark.Parameters.AddWithValue("project", projectId);
                mark.Parameters.AddWithValue("owner", ownerUserId);
                mark.Parameters.AddWithValue("branch", newName);
                await mark.ExecuteNonQueryAsync(cancellationToken);
            }
            await claim.CommitAsync(cancellationToken);
        }
        if (current == newName) return (await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken))!;
        var project = (await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken))!;
        var root = ProjectRoot(project);
        GitRunResult renamed;
        try
        {
            renamed = await engine.RunAsync(root, ["branch", "-m", current, newName], token: cancellationToken);
        }
        catch
        {
            await FinishRenameAsync(project, root, current, newName);
            throw;
        }
        if (renamed.Status != "succeeded")
        {
            await Store.SettleDefaultBranchRenameAsync(ownerUserId, projectId, null, CancellationToken.None);
            throw new GitOperationException($"The default branch could not be renamed: {TextBounds.BoundDiagnostic(Encoding.UTF8.GetString(renamed.Stderr).Trim(), 400)}");
        }
        try
        {
            if (!await Store.SettleDefaultBranchRenameAsync(ownerUserId, projectId, newName, cancellationToken))
                throw new CodingConflictException("The project was removed while its default branch was being renamed.");
        }
        catch (Exception failure)
        {
            // The row still names the old branch: put the ref back, or report both failures.
            var restored = await engine.RunAsync(root, ["branch", "-m", newName, current], token: CancellationToken.None);
            if (restored.Status != "succeeded")
                throw new AggregateException(
                    $"The rename of {current} to {newName} could not be recorded, and the branch could not be renamed back; rename it back with git.",
                    failure);
            await Store.SettleDefaultBranchRenameAsync(ownerUserId, projectId, null, CancellationToken.None);
            throw;
        }
        foreach (var branch in await Store.ListBranchesAsync(ownerUserId, projectId, includeRetired: false, cancellationToken))
            if (branch.ConversationExists) Notify(ownerUserId, branch.ConversationId);
        return (await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken))!;
    }

    // Whether the ref moved decides: the row follows the repository.
    private async Task FinishRenameAsync(CodingProject project, ExecRootDescriptor root, string current, string newName)
    {
        var moved = await engine.ResolveAsync(root, $"refs/heads/{newName}", CancellationToken.None) is not null
                    && await engine.ResolveAsync(root, $"refs/heads/{current}", CancellationToken.None) is null;
        await Store.SettleDefaultBranchRenameAsync(project.OwnerUserId, project.Id, moved ? newName : null, CancellationToken.None);
    }

    /// <summary>
    /// A turn or command starting while its project's default branch is being renamed waits for the
    /// rename: the holder has the project's git lane. A mark still there once the lane is free was left
    /// by a crash, and is settled here.
    /// </summary>
    internal async Task EnsureNotRenamingAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        if (branch.RenamingDefaultBranch is null) return;
        await FinishInterruptedRenameAsync(branch.OwnerUserId, branch.ProjectId, cancellationToken);
    }

    /// <summary>Settles a mark a crash left; passive (maintenance), only with the git of an environment already running.</summary>
    internal async Task FinishInterruptedRenameAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken, bool passive = false)
    {
        using var lane = await gates.EnterAsync(projectId, cancellationToken);
        var project = await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken);
        if (project is null) return;
        string? target;
        await using (var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken))
        await using (var command = new NpgsqlCommand(
            "SELECT renaming_default_branch FROM projects WHERE id = @id AND owner_user_id = @owner;", ownerDb.Connection))
        {
            command.Parameters.AddWithValue("id", projectId);
            command.Parameters.AddWithValue("owner", ownerUserId);
            target = await command.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (target is null) return;
        var root = ProjectRoot(project);
        await FinishRenameAsync(project, passive ? root.IfRunning() : root, project.DefaultBranch, target);
    }

    /// <summary>The conversation's git lane, which every change to its worktree's files holds.</summary>
    internal async Task<IDisposable> EnterGitLaneAsync(Guid conversationId, CancellationToken cancellationToken) =>
        await gates.EnterAsync(conversationId, cancellationToken);

    // Conversations and worktrees --------------------------------------------------------------------

    internal async Task<CodingConversationCreated> CreateConversationAsync(Guid ownerUserId, CodingProject project, Guid? agentId,
        string title, Guid? forkFromCheckpointId, CancellationToken cancellationToken, int? subagentNumber = null)
    {
        if (project.State != "ready") throw new CodingConflictException("The project is still being created.");
        var agent = agentId ?? project.DefaultAgentId
            ?? throw new ArgumentException("agentId is required: the project has no default agent.");
        string start;
        if (forkFromCheckpointId is { } fork)
        {
            var checkpoint = await Store.GetProjectCheckpointAsync(ownerUserId, project.Id, fork, cancellationToken)
                             ?? throw new KeyNotFoundException("The fork checkpoint was not found in this project.");
            var source = await Store.GetBranchAsync(ownerUserId, checkpoint.ConversationId, cancellationToken)
                         ?? throw new KeyNotFoundException("The fork checkpoint was not found in this project.");
            start = await StartCommitAsync(source, checkpoint, null, cancellationToken);
        }
        else start = await DefaultBranchTipAsync(ownerUserId, project.Id, agent, cancellationToken);
        var branch = await Store.InsertConversationAsync(ownerUserId, project, agent, title, start, forkFromCheckpointId,
            cancellationToken, subagentNumber);
        return await WithWorktreeAsync(branch, cancellationToken);
    }

    private async Task<string> DefaultBranchTipAsync(Guid ownerUserId, Guid projectId, Guid agentId, CancellationToken cancellationToken)
    {
        // A default-branch rename holds the project's git lane while git renames the branch: wait for it (or
        // finish one a crash left), then resolve the name it left rather than the one read before it.
        await FinishInterruptedRenameAsync(ownerUserId, projectId, cancellationToken);
        var defaultBranch = (await Store.GetProjectAsync(ownerUserId, projectId, cancellationToken))?.DefaultBranch
                            ?? throw new KeyNotFoundException("The project was not found.");
        return await engine.ResolveAsync(ExecRootDescriptor.Project(ownerUserId, agentId, projectId), $"refs/heads/{defaultBranch}",
                   cancellationToken)
               ?? throw new InvalidOperationException($"The project's {defaultBranch} branch is missing.");
    }

    // A failed worktree creation keeps the conversation: its next turn tries again (EnsureWorktreeAsync).
    private async Task<CodingConversationCreated> WithWorktreeAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        try { return new(await EnsureWorktreeAsync(branch, cancellationToken), null); }
        catch (Exception failure) when (failure is GitOperationException or InvalidOperationException or IOException)
        {
            return new((await Store.GetBranchAsync(branch.OwnerUserId, branch.ConversationId, cancellationToken))!, failure.Message);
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
        if (branch.WorktreeState is "removed" or "removing") throw CodingWorktreeUnavailableException.Removed();
        // An offline share is refused as such, not recorded as a worktree creation failure.
        await engine.RequireProjectTreeAsync(branch.OwnerUserId, branch.ProjectId, cancellationToken);
        // A worktree being cleaned (CodingMaintenance.ReclaimAsync) is settled when its lane is free.
        using var lease = await gates.EnterAsync(branch.ConversationId, cancellationToken);
        var current = await Store.GetBranchAsync(branch.OwnerUserId, branch.ConversationId, cancellationToken) ?? branch;
        if (current.WorktreeState == "present") return current;
        if (current.WorktreeState is "removed" or "removing") throw CodingWorktreeUnavailableException.Removed();
        if (current.WorktreeState == "reclaiming")
        {
            await Store.SettleReclaimAsync(current.OwnerUserId, current.ConversationId, null, cancellationToken);
            return (await Store.GetBranchAsync(current.OwnerUserId, current.ConversationId, cancellationToken))!;
        }
        try
        {
            var latest = await Store.LatestCheckpointAsync(current.OwnerUserId, current.ConversationId, cancellationToken);
            // A branch with messages has its first checkpoint from the start (CodingBranching.cs); its ref comes last, with the worktree.
            var branched = latest is { RefName: null } ? latest : null;
            var recorded = latest is not null && branched is null;
            if (!recorded) await RemoveInterruptedCreationAsync(current, cancellationToken);
            if (!Directory.Exists(Worktree(current).ServerAdministration))
                await engine.AddWorktreeAsync(current.ProjectRoot, current.ConversationId, current.BranchName, current.BaseCommit,
                    cancellationToken);
            if (branched is not null) await FinishBranchedWorktreeAsync(current, branched, cancellationToken);
            else if (!recorded)
            {
                var tree = await engine.TreeOfAsync(current.BuildRoot, current.BaseCommit, cancellationToken);
                var id = Guid.NewGuid();
                var reference = GitEngine.CheckpointRef(current.ConversationId, id);
                await engine.CreateRefAsync(current.BuildRoot, reference, current.BaseCommit, cancellationToken);
                await Store.InsertCheckpointAsync(current.OwnerUserId, new(id, current.ConversationId, CodingCheckpointKind.Base, null, null, reference,
                    current.BaseCommit, tree, "Branch created", 0, 0, 0, []), cancellationToken);
            }
            await ProjectFromConversation.CarryFilesAsync(Store, workspaces, current, Worktree(current).ServerPath, cancellationToken);
            await SetWorktreeStateAsync(current, "present", null, cancellationToken);
            await Store.ResolveDiagnosticsAsync(current.OwnerUserId, current.ProjectId, current.ConversationId, ["worktree_unavailable"], null,
                cancellationToken);
            return (await Store.GetBranchAsync(current.OwnerUserId, current.ConversationId, cancellationToken))!;
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            await SetWorktreeStateAsync(current, "pending", failure.Message, CancellationToken.None);
            await DiagnoseAsync(current, null, "worktree_unavailable", "creation_failed",
                "The conversation's worktree could not be created: " + failure.Message);
            throw new CodingWorktreeUnavailableException(
                "This coding conversation's worktree could not be created, so nothing was run: " + failure.Message, failure);
        }
    }

    // git worktree add creates the branch first and then checks the files out. One that was cancelled or killed leaves
    // the branch, which git refuses to create again, or a directory with only some of the files. The creation's base
    // checkpoint was never recorded, so nothing has worked in the worktree yet: remove both and create them again.
    private async Task RemoveInterruptedCreationAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        var worktree = Worktree(branch);
        if (Directory.Exists(worktree.ServerAdministration) || Directory.Exists(worktree.ServerPath))
            await engine.RemoveWorktreeAsync(branch.ProjectRoot, branch.ConversationId, cancellationToken);
        var reference = $"refs/heads/{branch.BranchName}";
        if (await engine.ResolveAsync(branch.ProjectRoot, reference, cancellationToken) == branch.BaseCommit)
            await engine.DeleteRefsAsync(branch.ProjectRoot, [reference], cancellationToken);
    }

    /// <summary>
    /// Records the worktree state and publishes a new conversation snapshot (its
    /// <c>coding.worktreeState</c>), so an open conversation sees creation, failure and removal live.
    /// </summary>
    internal async Task SetWorktreeStateAsync(CodingBranch branch, string state, string? error, CancellationToken cancellationToken)
    {
        await Store.SetWorktreeStateAsync(branch.OwnerUserId, branch.ConversationId, state, error, cancellationToken);
        Notify(branch.OwnerUserId, branch.ConversationId);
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
        var latest = await Store.LatestCheckpointAsync(ownerUserId, worktree.ConversationId, cancellationToken);
        if (latest is not null && latest.TreeSha == tree.TreeSha)
        {
            await Store.ResolveDiagnosticsAsync(ownerUserId, worktree.Branch.ProjectId, worktree.ConversationId, ["snapshot_failed"], null,
                cancellationToken);
            return null;
        }
        var parent = latest?.CommitSha ?? await engine.HeadAsync(worktree.Root, cancellationToken);
        var number = await Store.CountCheckpointsAsync(ownerUserId, worktree.ConversationId, runId, CodingCheckpointKind.Snapshot,
            cancellationToken) + 1;
        var stats = await engine.DiffStatsAsync(worktree.Root, latest?.TreeSha ?? await engine.TreeOfAsync(worktree.Root, parent,
            cancellationToken), tree.TreeSha, cancellationToken);
        var commit = await engine.CommitTreeAsync(worktree.Root, tree.TreeSha, [parent],
            $"Harness snapshot {number} of run {runId:D}\n\nHarness-Conversation: {worktree.ConversationId:D}\nHarness-Run: {runId:D}",
            engine.HarnessIdentity(), cancellationToken);
        var reference = GitEngine.SnapshotRef(worktree.ConversationId, runId, number);
        await engine.CreateRefAsync(worktree.Root, reference, commit, cancellationToken);
        var checkpoint = await Store.InsertCheckpointAsync(worktree.Branch.OwnerUserId, new(Guid.NewGuid(), worktree.ConversationId, CodingCheckpointKind.Snapshot,
            runId, runSequence, reference, commit, tree.TreeSha, null, stats.FilesChanged, stats.Insertions, stats.Deletions,
            tree.OmittedFiles.Take(GitEngine.MaximumOmittedReported).ToArray()), cancellationToken);
        await Store.ResolveDiagnosticsAsync(ownerUserId, worktree.Branch.ProjectId, worktree.ConversationId, ["snapshot_failed"], null,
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
            var branch = await Store.GetBranchAsync(worktree.Branch.OwnerUserId, worktree.ConversationId, cancellationToken) ?? worktree.Branch;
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
                await Store.ResolveDiagnosticsAsync(ownerUserId, branch.ProjectId, branch.ConversationId, ["turn_commit_failed"], null, cancellationToken);
                return null;
            }
            var (agentName, request) = await TurnTextAsync(ownerUserId, runId, cancellationToken);
            var stats = await engine.DiffStatsAsync(worktree.Root, tipTree, tree.TreeSha, cancellationToken);
            var id = Guid.NewGuid();
            var message = TurnCommitMessage(agentName, request, stats, runId, branch.ConversationId, id, tree.OmittedFiles.Count);
            var commit = await engine.CommitTreeAsync(worktree.Root, tree.TreeSha, [tip], message,
                engine.AgentIdentity(agentName, branch.AgentId), cancellationToken);
            await engine.MoveRefAsync(worktree.Root, $"refs/heads/{branch.BranchName}", commit, tip, cancellationToken);
            await engine.ResetIndexAsync(worktree.Root, cancellationToken);
            var reference = GitEngine.CheckpointRef(branch.ConversationId, id);
            await engine.CreateRefAsync(worktree.Root, reference, commit, cancellationToken);
            var checkpoint = await Store.InsertCheckpointAsync(worktree.Branch.OwnerUserId, new(id, branch.ConversationId, CodingCheckpointKind.Turn, runId, null,
                reference, commit, tree.TreeSha, TextBounds.BoundDiagnostic(FirstLine(request), CodingSchema.MaximumCheckpointLabelLength),
                stats.FilesChanged, stats.Insertions, stats.Deletions,
                tree.OmittedFiles.Take(GitEngine.MaximumOmittedReported).ToArray()), cancellationToken);
            await Store.ResolveDiagnosticsAsync(ownerUserId, branch.ProjectId, branch.ConversationId, ["turn_commit_failed"], null, cancellationToken);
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
        if (subject.Length > 72) subject = TextBounds.Truncate(subject, 72).TrimEnd();
        var body = new StringBuilder(subject).Append("\n\n")
            .Append($"{stats.FilesChanged} file(s) changed, {stats.Insertions} insertion(s), {stats.Deletions} deletion(s).\n");
        if (omitted > 0) body.Append($"{omitted} untracked file(s) above 5 MiB were left out.\n");
        body.Append($"\nHarness-Run: {runId:D}\nHarness-Conversation: {conversationId:D}\nHarness-Checkpoint: {checkpointId:D}\n");
        return body.ToString();
    }

    private async Task<(string AgentName, string Request)> TurnTextAsync(Guid ownerUserId, Guid runId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("""
            SELECT a.name, COALESCE((SELECT m.content FROM messages m WHERE m.run_id = r.id AND m.run_sequence = 0
                AND m.role = 'user' LIMIT 1), '')
            FROM runs r JOIN conversations c ON c.id = r.conversation_id JOIN agents a ON a.id = c.agent_id
            WHERE r.id = @run AND r.owner_user_id = @owner;
            """, connection);
        command.Parameters.AddWithValue("run", runId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return ("Agent", "");
        // An isolated subagent's resumed activation starts with its message's frame line; the subject is the message.
        var request = reader.GetString(1);
        const string Frame = "[Harness agent message]";
        if (request.StartsWith(Frame, StringComparison.Ordinal) && request.IndexOf('\n') is var end and > 0) request = request[(end + 1)..];
        return (reader.GetString(0), request);
    }

    /// <summary>What git_checkpoint save and the user's milestone answer when the worktree equals the branch tip.</summary>
    internal const string NothingToSave = "Nothing changed since the last commit.";

    /// <summary>
    /// A named milestone commit on the branch (git_checkpoint save, and the user's own milestone:
    /// <see cref="SaveUserMilestoneAsync"/>, with no run). Null when nothing changed since the last commit.
    /// </summary>
    internal async Task<CodingCheckpoint?> SaveMilestoneAsync(CodingWorktree worktree, Guid? runId, int? runSequence, string message,
        string agentName, CancellationToken cancellationToken)
    {
        using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
        var branch = await Store.GetBranchAsync(worktree.Branch.OwnerUserId, worktree.ConversationId, cancellationToken) ?? worktree.Branch;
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
            $"{message}\n\n{(runId is { } run ? $"Harness-Run: {run:D}\n" : "")}Harness-Conversation: {branch.ConversationId:D}\nHarness-Checkpoint: {id:D}",
            engine.AgentIdentity(agentName, branch.AgentId), cancellationToken);
        await engine.MoveRefAsync(worktree.Root, $"refs/heads/{branch.BranchName}", commit, tip, cancellationToken);
        await engine.ResetIndexAsync(worktree.Root, cancellationToken);
        var reference = GitEngine.CheckpointRef(branch.ConversationId, id);
        await engine.CreateRefAsync(worktree.Root, reference, commit, cancellationToken);
        return await Store.InsertCheckpointAsync(worktree.Branch.OwnerUserId, new(id, branch.ConversationId, CodingCheckpointKind.Milestone, runId, runSequence,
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
        IReadOnlyList<string>? paths, string scope, string origin, CancellationToken cancellationToken, Guid? claim = null,
        CodingCheckpoint? transcript = null)
    {
        using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
        var restore = await MoveFilesAsync(worktree, checkpoint, paths, cancellationToken);
        var branch = restore.Branch;
        try
        {
            // The owner's transaction opens only now: every git step above and below runs outside it.
            await using var ownerDb = await Store.BeginAsync(branch.OwnerUserId, CancellationToken.None);
            var rewind = await RecordRestoreAsync(ownerDb, branch.ConversationId, restore, scope, origin, claim, null, transcript);
            await ownerDb.CommitAsync(CancellationToken.None);
            Notify(branch.OwnerUserId, branch.ConversationId);
            return new(rewind, restore.Source, restore.Changed, restore.ResetTo);
        }
        catch (Exception failure)
        {
            await PutRestoreBackAsync(worktree, restore, failure);
            throw;
        }
    }

    /// <summary>
    /// The user's own sync (<see cref="SyncWithBaseAsync"/>) rebases the branch: every commit made before it is
    /// replaced by one with the same message on the new base, while the checkpoints recorded before it still name the
    /// replaced commits. Restoring files and branch to such a commit would drop the base branch's changes from the
    /// files and leave the branch at its first start, discarding the sync. So a whole restore to a checkpoint the sync
    /// rebased goes to the commit that replaced it (found by the <c>Harness-Checkpoint</c> line every turn and
    /// milestone commit carries), and one to the branch start goes to the commit the sync put the branch on: the same
    /// turn, with the sync kept, files and branch in agreement. Null when no sync of the user's followed the checkpoint
    /// or its commit is still on the branch. A checkpoint with no commit of its own on the synced branch (a mid-turn
    /// snapshot, or a change the base branch already contained) is refused rather than restored over the sync.
    /// </summary>
    private async Task<string?> SyncedCounterpartAsync(CodingBranch branch, ExecRootDescriptor root, CodingCheckpoint checkpoint, string tip,
        CancellationToken cancellationToken)
    {
        if (!await Store.UserSyncFollowsAsync(branch.OwnerUserId, branch.ConversationId, checkpoint.Sequence, cancellationToken)) return null;
        if (checkpoint.Kind == CodingCheckpointKind.Base)
            return await engine.MergeBaseAsync(root, $"refs/heads/{branch.BaseBranch}", tip, cancellationToken) is { } start
                   && start != checkpoint.CommitSha ? start : null;
        if (await engine.IsAncestorAsync(root, checkpoint.CommitSha, tip, cancellationToken)) return null;
        var replaced = checkpoint.Kind == CodingCheckpointKind.Snapshot ? null
            : await engine.FindCommitByMessageAsync(root, tip, $"Harness-Checkpoint: {checkpoint.OriginalId:D}", cancellationToken);
        return replaced ?? throw new CodingConflictException(
            $"Checkpoint {checkpoint.Sequence} was recorded before you synced this branch with {branch.BaseBranch}, and the synced branch has no commit of its own for it, " +
            "so restoring it would discard the sync. Restore the checkpoint of a finished turn instead, or ask the agent to revert the change in a turn.");
    }

    private sealed record MovedFiles(CodingBranch Branch, CodingCheckpoint Source, string SafetyBase, string SafetyCommit, string PreviousTip,
        string? ResetTo, int Changed);

    // From the first file write on, the restore is completed and recorded, or undone: a cancelled
    // request never leaves files half-restored without a rewind row (each git step is bounded by the
    // runner's timeout). The caller holds the conversation's git lane.
    private async Task<MovedFiles> MoveFilesAsync(CodingWorktree worktree, CodingCheckpoint? checkpoint,
        IReadOnlyList<string>? paths, CancellationToken cancellationToken)
    {
        var branch = await Store.GetBranchAsync(worktree.Branch.OwnerUserId, worktree.ConversationId, cancellationToken) ?? worktree.Branch;
        if (branch.SyncOperation is not null)
            throw new CodingConflictException("A git_sync is in progress; continue or abort it before restoring files.");
        var root = worktree.Root;
        var tip = await engine.HeadAsync(root, cancellationToken);
        var latest = await Store.LatestCheckpointAsync(branch.OwnerUserId, branch.ConversationId, cancellationToken);
        var source = checkpoint ?? latest ?? throw new InvalidOperationException("The conversation has no checkpoint.");
        if (checkpoint is null && paths is null) throw new ArgumentException("A whole restore needs a checkpoint.");
        var sourceCommit = checkpoint?.CommitSha ?? tip;
        if (await engine.ResolveAsync(root, sourceCommit + "^{commit}", cancellationToken) is null)
            throw new CodingConflictException("That checkpoint's commit is no longer available (retention removed it).");
        // A whole restore to a checkpoint the user's own sync rebased goes to that state as it is on the synced branch.
        var synced = checkpoint is not null && paths is null
            ? await SyncedCounterpartAsync(branch, root, checkpoint, tip, cancellationToken)
            : null;
        if (synced is not null) sourceCommit = synced;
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
        var sourceTree = synced is not null ? await engine.TreeOfAsync(root, synced, cancellationToken)
            : checkpoint?.TreeSha ?? await engine.TreeOfAsync(root, tip, cancellationToken);
        var changed = await engine.ChangedPathsAsync(root, sourceTree, current.TreeSha,
            relative?.Where(path => path != ".").ToArray() is { Length: > 0 } filtered ? filtered : null, cancellationToken);
        var mutation = CancellationToken.None;
        string? resetTo = null;
        var moved = new MovedFiles(branch, source, safetyBase, safetyCommit, tip, resetTo, changed.Count);
        try
        {
            await engine.RestorePathsAsync(root, sourceCommit, changed, mutation);
            if (synced is not null)
            {
                if (synced != tip)
                {
                    await engine.MoveRefAsync(root, $"refs/heads/{branch.BranchName}", synced, tip, mutation);
                    resetTo = synced;
                    await engine.ResetIndexAsync(root, mutation);
                }
            }
            else if (checkpoint is not null && relative is null)
            {
                foreach (var candidate in await Store.BranchCheckpointsThroughAsync(branch.OwnerUserId, branch.ConversationId, checkpoint.Sequence, 50,
                             mutation))
                {
                    if (!await engine.IsAncestorAsync(root, candidate.CommitSha, tip, mutation)) continue;
                    if (candidate.CommitSha != tip)
                    {
                        await engine.MoveRefAsync(root, $"refs/heads/{branch.BranchName}", candidate.CommitSha, tip, mutation);
                        resetTo = candidate.CommitSha;
                        await engine.ResetIndexAsync(root, mutation);
                    }
                    break;
                }
            }
            return moved with { ResetTo = resetTo };
        }
        catch (Exception failure)
        {
            await PutRestoreBackAsync(worktree, moved with { ResetTo = resetTo }, failure);
            throw;
        }
    }

    // Records a completed restore and ends the claim that kept the conversation idle while it ran.
    private async Task<CodingRewind> RecordRestoreAsync(OwnerTransaction ownerDb, Guid conversationId, MovedFiles restore, string scope,
        string origin, Guid? claim, Guid? editedRunId, CodingCheckpoint? transcript = null)
    {
        if (claim is { } held
            && !await CodingStore.SettleGitOperationAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, held, CancellationToken.None))
            throw new CodingConflictException("The conversation's restore lost its claim during a server restart.");
        return await CodingStore.InsertRewindAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, restore.Source, scope, origin,
            restore.SafetyBase, restore.SafetyCommit, restore.PreviousTip, restore.ResetTo, restore.Changed, CancellationToken.None, editedRunId, transcript);
    }

    // Nothing records this restore: put the files and branch back to the safety point.
    private async Task PutRestoreBackAsync(CodingWorktree worktree, MovedFiles restore, Exception failure)
    {
        try
        {
            await ReturnToSafetyPointAsync(worktree, restore.SafetyCommit, restore.PreviousTip, restore.ResetTo, CancellationToken.None);
        }
        catch (Exception putBack)
        {
            if (logger.IsEnabled(LogLevel.Error))
                logger.LogError(new AggregateException(failure, putBack),
                    "A failed restore of conversation {ConversationId} could not be put back", restore.Branch.ConversationId);
            throw new CodingConflictException(
                $"The restore failed ({TextBounds.BoundDiagnostic(failure.Message, 300)}) and the files could not be put back " +
                $"({TextBounds.BoundDiagnostic(putBack.Message, 300)}). The previous files and branch tip are kept under " +
                $"{restore.SafetyBase}/files and {restore.SafetyBase}/tip.");
        }
    }

    /// <summary>
    /// User rewind (API, /undo). Checked and claimed under the conversation row lock that turn
    /// admission holds while applying pending rewinds, refused while the conversation has active work
    /// (D1.9), and validated so that the next admission can apply it. The files move with no lock held:
    /// the claim refuses admissions and other rewinds until the rewind is recorded. With
    /// <paramref name="filesCheckpointId"/> (/undo over the user's own sync or milestone) the files and branch go to
    /// that checkpoint while the transcript is rewound to <paramref name="checkpointId"/>'s run.
    /// </summary>
    internal async Task<CodingRestoreOutcome> RewindAsync(Guid ownerUserId, Guid conversationId, Guid checkpointId, string scope,
        CancellationToken cancellationToken, Guid? filesCheckpointId = null)
    {
        var branch = await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken);
        var checkpoint = await Store.GetCheckpointAsync(ownerUserId, conversationId, checkpointId, cancellationToken)
                         ?? throw new KeyNotFoundException("Checkpoint was not found in this conversation.");
        var files = filesCheckpointId is { } filesId
            ? await Store.GetCheckpointAsync(ownerUserId, conversationId, filesId, cancellationToken)
              ?? throw new KeyNotFoundException("Checkpoint was not found in this conversation.")
            : null;
        Guid claim;
        await using (var ownerDb = await Store.BeginAsync(ownerUserId, cancellationToken))
        {
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            await CodingStore.LockIdleConversationAsync(connection, transaction, ownerUserId, conversationId, "rewind", cancellationToken);
            if (scope == "files_and_conversation"
                && await CodingStore.ConversationRewindRefusalAsync(connection, transaction, conversationId, checkpoint, cancellationToken)
                    is { } refusal)
                throw new ArgumentException(refusal);
            RequireSettled(conversationId, "rewind");
            claim = await CodingStore.ClaimGitOperationAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
            await ownerDb.CommitAsync(CancellationToken.None);
        }
        try
        {
            // The files moved: the rewind is recorded whatever the request does.
            return await RestoreAsync(Worktree(branch), files ?? checkpoint, null, scope, "user", cancellationToken, claim,
                files is null ? null : checkpoint);
        }
        catch
        {
            await Store.ReleaseGitOperationAsync(ownerUserId, conversationId, claim);
            throw;
        }
    }

    /// <summary>
    /// Redoes the newest redoable user rewind (files back to its safety point, branch back to its
    /// old tip) and cancels it, checked and claimed under the same conversation lock as rewind creation.
    /// </summary>
    internal async Task<CodingRewind> RedoAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        var branch = await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken);
        var worktree = Worktree(branch);
        using var lease = await gates.EnterAsync(conversationId, cancellationToken);
        CodingRewind rewind;
        Guid claim;
        await using (var ownerDb = await Store.BeginAsync(ownerUserId, cancellationToken))
        {
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            await CodingStore.LockIdleConversationAsync(connection, transaction, ownerUserId, conversationId, "redo", cancellationToken);
            RequireSettled(conversationId, "redo");
            rewind = await CodingStore.RedoableRewindAsync(connection, transaction, conversationId, cancellationToken)
                     ?? throw new CodingConflictException(
                         "There is no rewind to redo (a new turn started, you synced or saved a milestone since, or it was already redone).");
            claim = await CodingStore.ClaimGitOperationAsync(connection, transaction, ownerUserId, conversationId, cancellationToken);
            await ownerDb.CommitAsync(CancellationToken.None);
        }
        try
        {
            // Once files move, the redo runs to its recorded end whatever the request does; a failed
            // redo leaves the rewind redoable, and a retry continues from a branch already moved back.
            await ReturnToSafetyPointAsync(worktree, rewind, CancellationToken.None);
            await using var ownerDb = await Store.BeginAsync(ownerUserId, CancellationToken.None);
            if (!await CodingStore.SettleGitOperationAsync(ownerDb.Connection, ownerDb.Transaction, conversationId, claim, CancellationToken.None)
                || !await CodingStore.MarkRedoneAsync(ownerDb.Connection, ownerDb.Transaction, rewind.Id, CancellationToken.None))
                throw new CodingConflictException("The rewind changed state while it was being redone.");
            await ownerDb.CommitAsync(CancellationToken.None);
        }
        catch
        {
            await Store.ReleaseGitOperationAsync(ownerUserId, conversationId, claim);
            throw;
        }
        Notify(ownerUserId, conversationId);
        // Wakes held by the pending rewind are due again; the scheduler does not poll held ones.
        wakes?.Signal();
        return rewind with { State = "redone" };
    }

    private Task ReturnToSafetyPointAsync(CodingWorktree worktree, CodingRewind rewind, CancellationToken cancellationToken) =>
        ReturnToSafetyPointAsync(worktree, rewind.SafetyCommit, rewind.PreviousTip, rewind.ResetTip, cancellationToken);

    // Redo's git part (also the undo of a restore that could not be recorded): the branch back to
    // its old tip (when the restore reset it; a branch already back there stays) and the files back
    // to the safety point. The caller holds the conversation's git lane.
    private async Task ReturnToSafetyPointAsync(CodingWorktree worktree, string safetyCommit, string previousTip, string? resetTip,
        CancellationToken cancellationToken)
    {
        var root = worktree.Root;
        if (resetTip is { } reset)
        {
            var tip = await engine.HeadAsync(root, cancellationToken);
            if (tip != reset && tip != previousTip)
                throw new CodingConflictException("The branch moved since the rewind, so redo cannot restore it safely.");
            if (tip == reset)
            {
                await engine.MoveRefAsync(root, $"refs/heads/{worktree.Branch.BranchName}", previousTip, reset, cancellationToken);
                await engine.ResetIndexAsync(root, cancellationToken);
            }
        }
        var current = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
        var safetyTree = await engine.TreeOfAsync(root, safetyCommit, cancellationToken);
        var changed = await engine.ChangedPathsAsync(root, safetyTree, current.TreeSha, null, cancellationToken);
        await engine.RestorePathsAsync(root, safetyCommit, changed, cancellationToken);
    }

    /// <summary>The run worker still holds the conversation: a run is executing or settling (its turn commit pending).</summary>
    internal bool IsSettling(Guid conversationId) => settlement?.HoldsConversation(conversationId) == true;

    // The run's settlement (its turn commit included) follows its terminal status. A rewind, redo
    // or edit in that window would race the turn commit on the conversation's files and branch.
    private void RequireSettled(Guid conversationId, string operation)
    {
        if (IsSettling(conversationId))
            throw new CodingSettlingException(
                $"Cannot {operation} while the conversation's last turn is still settling (its changes are being committed); retry in a moment.");
    }

    /// <summary>
    /// Edit and resend, first part: inside the caller's transaction, which holds the conversation row lock
    /// and has refused active work and validated <paramref name="runId"/> as a visible settled turn. Finds
    /// the restore point and claims the conversation; the caller commits, then calls
    /// <see cref="EditTurnAsync"/> with no transaction held.
    /// </summary>
    internal async Task<CodingEditClaim> ClaimEditTurnAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerUserId, Guid conversationId, Guid runId, CancellationToken cancellationToken)
    {
        RequireSettled(conversationId, "edit a message");
        var pointId = await CodingStore.EditRestorePointAsync(connection, transaction, conversationId, runId, cancellationToken)
                      ?? throw new CodingConflictException("No checkpoint records this conversation's files before that turn.");
        return new(pointId, await CodingStore.ClaimGitOperationAsync(connection, transaction, ownerUserId, conversationId, cancellationToken));
    }

    /// <summary>
    /// Edit and resend in a coding conversation (the web's Edit on a user message). Files return to how
    /// they were when that turn started (<see cref="CodingStore.EditRestorePointAsync"/>) under the claim,
    /// with no transaction held. Then one transaction records a files-and-conversation rewind that also
    /// hides that turn and <paramref name="admit"/> admits the edited turn, which applies it, and commits
    /// both. When the admission is refused that transaction rolls back and the files and branch are put
    /// back, so no rewind is left. If putting them back fails after a refusal the rewind is recorded
    /// pending (so redo can return them), and <see cref="CodingEditRestoreKeptException"/> says so.
    /// </summary>
    internal async Task<(CodingRestoreOutcome? Restore, ConversationTurnAdmissionOutcome Admission)> EditTurnAsync(
        Guid ownerUserId, Guid conversationId, Guid runId, CodingEditClaim claim,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<ConversationTurnAdmissionOutcome>> admit, CancellationToken cancellationToken)
    {
        var settled = false;
        try
        {
            var branch = await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken);
            var worktree = Worktree(branch);
            var point = await Store.GetCheckpointAsync(ownerUserId, conversationId, claim.RestorePoint, cancellationToken)
                        ?? throw new InvalidOperationException("The edit's restore checkpoint disappeared.");
            using var lease = await gates.EnterAsync(conversationId, cancellationToken);
            var restore = await MoveFilesAsync(worktree, point, null, cancellationToken);
            ConversationTurnAdmissionOutcome admission;
            CodingRewind rewind;
            try
            {
                await using var ownerDb = await Store.BeginAsync(ownerUserId, CancellationToken.None);
                await using (var conversationLock = new NpgsqlCommand(
                    "SELECT 1 FROM conversations WHERE id = @conversation AND owner_user_id = @owner FOR UPDATE;",
                    ownerDb.Connection, ownerDb.Transaction))
                {
                    conversationLock.Parameters.AddWithValue("conversation", conversationId);
                    conversationLock.Parameters.AddWithValue("owner", ownerUserId);
                    await conversationLock.ExecuteNonQueryAsync(CancellationToken.None);
                }
                rewind = await RecordRestoreAsync(ownerDb, conversationId, restore, "files_and_conversation", "user", claim.Claim, runId);
                admission = await admit(ownerDb.Connection, ownerDb.Transaction);
                if (admission.Status == ConversationTurnAdmissionStatus.Admitted)
                {
                    await ownerDb.CommitAsync(CancellationToken.None);
                    settled = true;
                    return (new(rewind, restore.Source, restore.Changed, restore.ResetTo), admission);
                }
            }
            catch (Exception failure)
            {
                await PutBackAsync(worktree, restore, failure);
                throw;
            }
            await PutBackAsync(worktree, restore, null);
            return (null, admission);

            // Not cancellable: once files moved, they are put back (or the rewind is kept) whatever the request does.
            async Task PutBackAsync(CodingWorktree target, MovedFiles moved, Exception? admissionFailure)
            {
                try
                {
                    await ReturnToSafetyPointAsync(target, moved.SafetyCommit, moved.PreviousTip, moved.ResetTo, CancellationToken.None);
                }
                catch (Exception failure) when (failure is GitOperationException or CodingConflictException or InvalidOperationException
                                                    or IOException)
                {
                    if (logger.IsEnabled(LogLevel.Error))
                        logger.LogError(failure, "Files of conversation {ConversationId} could not be put back after a refused edit",
                            conversationId);
                    // A refused (not failed) admission keeps the rewind pending so redo returns the
                    // files. After a failed one no rewind is recorded; the safety ref remains.
                    var kept = admissionFailure is null;
                    if (kept)
                    {
                        await using var ownerDb = await Store.BeginAsync(ownerUserId, CancellationToken.None);
                        await RecordRestoreAsync(ownerDb, conversationId, moved, "files_and_conversation", "user", claim.Claim, runId);
                        await ownerDb.CommitAsync(CancellationToken.None);
                        settled = true;
                    }
                    throw new CodingEditRestoreKeptException(moved.Source.Sequence, kept, moved.SafetyBase, failure);
                }
                // No rewind row records them, so its safety refs would be orphans.
                try
                {
                    await engine.DeleteRefsAsync(target.Branch.ProjectRoot,
                        [moved.SafetyBase + "/files", moved.SafetyBase + "/tip"], CancellationToken.None);
                }
                catch (GitOperationException failure)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning(failure, "Safety refs of a refused edit in conversation {ConversationId} could not be deleted",
                            conversationId);
                }
            }
        }
        finally
        {
            if (!settled) await Store.ReleaseGitOperationAsync(ownerUserId, conversationId, claim.Claim);
        }
    }


    /// <summary>
    /// /undo: undoes the newest committed turn that is still part of the conversation, rewinding files and
    /// conversation to the state before it (files only when only the branch creation precedes it). Repeated, it
    /// steps back one turn each time; turns an earlier rewind hid are never a target. When the user synced or saved
    /// a milestone between that state and the undone turn, the files and branch go to that checkpoint (how they were
    /// when the undone turn started) and the transcript to the same turn as otherwise, so the user's commit or
    /// rebase is kept (<see cref="CodingStore.FindUndoTargetAsync"/>).
    /// </summary>
    internal async Task<CodingRestoreOutcome> UndoAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken);
        var (target, any, rewound, files) = await Store.FindUndoTargetAsync(ownerUserId, conversationId, cancellationToken);
        if (!any) throw new CodingConflictException("Nothing to undo: no turn has committed changes yet.");
        if (target is { } checkpoint)
            return await RewindAsync(ownerUserId, conversationId, checkpoint, "files_and_conversation", cancellationToken, files);
        // A files-only restore would replace the open rewind and so lose the transcript part of it.
        if (rewound)
            throw new CodingConflictException(
                "Nothing earlier to undo: the conversation is already rewound to its first committed turn. /redo returns what was undone; the files of the branch start can be restored from Checkpoints.");
        if (files is { } own) return await RewindAsync(ownerUserId, conversationId, own, "files", cancellationToken);
        var start = await Store.GetBaseCheckpointAsync(ownerUserId, conversationId, cancellationToken)
            ?? throw new CodingConflictException("The branch-creation checkpoint is no longer listed; rewind from the checkpoints list instead.");
        return await RewindAsync(ownerUserId, conversationId, start.Id, "files", cancellationToken);
    }

    // Mode -----------------------------------------------------------------------------------------

    /// <summary>
    /// D1.5 mode switch. Refused while a turn is active. Switching to plan with running background
    /// jobs or open Build-mode terminals requires <paramref name="cancelRunning"/>: their sandbox
    /// cannot be narrowed, so the jobs are cancelled, the terminals closed (confirmed) and the
    /// switch proceeds only if no other work appeared in the meantime.
    /// </summary>
    internal async Task<(CodingMode Mode, long Revision)> SetModeAsync(Guid ownerUserId, Guid conversationId, CodingMode mode,
        long? expectedRevision, bool cancelRunning, CancellationToken cancellationToken, CodingPlanConfirmation? confirmation = null)
    {
        var (current, revision, running, openTerminals) = await Store.SetModeAsync(ownerUserId, conversationId, mode,
            expectedRevision, cancellationToken, confirmation);
        if (running.Count == 0 && openTerminals.Count == 0)
        {
            Notify(ownerUserId, conversationId);
            return (current, revision);
        }
        if (!cancelRunning)
            throw new CodingRunningJobsException(running, openTerminals);
        // Only a confirmed cancellation may still be awaiting process settlement at the final check.
        // A job that finished independently needs no exemption.
        var cancelled = new HashSet<Guid>();
        if (running.Count > 0)
        {
            var jobs = execJobs ?? throw new InvalidOperationException("Background job cancellation is unavailable.");
            foreach (var job in running)
            {
                var result = await jobs.CancelAsync(ownerUserId, conversationId, job, cancellationToken);
                if (result.Found && result.Status == "cancelled") cancelled.Add(job);
            }
        }
        if (openTerminals.Count > 0
            && !await (terminals ?? throw new InvalidOperationException("Terminal cleanup is unavailable."))
                .CloseConversationAsync(ownerUserId, conversationId, openTerminals))
            throw new CodingConflictException(
                "A terminal could not be confirmed closed, so the mode is unchanged; its cleanup is retried. Close it in the Terminal pane, then switch.");
        var (changed, changedRevision, _, _) = await Store.SetModeAsync(ownerUserId, conversationId, mode, revision,
            cancellationToken, cancelledJobs: cancelled);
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
        var notified = await Store.NotifiedTipAsync(branch.OwnerUserId, branch.ConversationId, cancellationToken);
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
        // Read by the Projects section, repeatedly: only from a running environment.
        var root = ProjectRoot(project).IfRunning();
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

    /// <summary>
    /// The live worktree (captured through the private index, serialized with the conversation's
    /// other git work) against <paramref name="from"/>: change stats and the bounded patch text.
    /// </summary>
    internal async Task<CodingWorktreeDiff> WorktreeDiffAsync(CodingWorktree worktree, string from, IReadOnlyList<string>? paths,
        bool statOnly, int maximumBytes, CancellationToken cancellationToken)
    {
        var tree = await CaptureAsync(worktree, cancellationToken);
        var fromTree = await engine.TreeOfAsync(worktree.Root, from, cancellationToken);
        var stats = await engine.DiffStatsAsync(worktree.Root, fromTree, tree.TreeSha, cancellationToken);
        var (text, truncated) = await engine.DiffAsync(worktree.Root, fromTree, tree.TreeSha, paths, statOnly, maximumBytes,
            cancellationToken);
        return new(stats, text, truncated, tree.OmittedFiles);
    }

    // The diff base "base": no common history is an error here (GitEngine.MergeBaseAsync returns null for it).
    internal async Task<string> MergeBaseAsync(CodingWorktree worktree, CancellationToken cancellationToken) =>
        await engine.MergeBaseAsync(worktree.Root, $"refs/heads/{worktree.Branch.BaseBranch}", "HEAD", cancellationToken)
        ?? throw new GitOperationException($"This branch shares no history with {worktree.Branch.BaseBranch}.");

    /// <summary>
    /// git_sync (GAP-REPORT §4.4): brings the base branch (the default branch, or an isolated subagent's source branch)
    /// into the conversation branch, keeping conflict state in <c>coding_conversations.sync_operation</c> until
    /// continue/abort settles it. A completed sync is recorded as a branch-commit checkpoint. Continue and abort also drive
    /// a squash merge from a subagent (<see cref="SquashAsync"/>). <paramref name="runId"/> is the run whose tool called;
    /// null for the user's own sync (<see cref="SyncWithBaseAsync"/>), whose checkpoint then has no run.
    /// </summary>
    internal async Task<GitSyncOutcome> SyncAsync(CodingWorktree worktree, string action, string? strategy, Guid? runId,
        int? runSequence, string agentName, CancellationToken cancellationToken)
    {
        using var lease = await gates.EnterAsync(worktree.ConversationId, cancellationToken);
        var branch = await Store.GetBranchAsync(worktree.Branch.OwnerUserId, worktree.ConversationId, cancellationToken) ?? worktree.Branch;
        var root = worktree.Root;
        var identity = engine.AgentIdentity(agentName, branch.AgentId);
        GitSyncOutcome outcome;
        bool merge;
        if (action != "start" && branch.SyncOperation == "squash")
            return await ContinueOrAbortSquashAsync(worktree, branch, action,
                runId ?? throw new InvalidOperationException("A merge from a subagent is continued or aborted by a run."), runSequence, agentName,
                cancellationToken);
        // An isolated member whose parent is merging its branch (a squash left in conflicts) syncs after that merge ends: the
        // merge records the member's merged state when it completes, which a sync now would leave behind (RecordSyncedSourceAsync).
        if (action != "abort" && await IsBeingMergedAsync(branch, cancellationToken))
            throw new CodingConflictException("Your parent is merging your branch (its git_sync is in conflicts); sync after it continues or " +
                "aborts that merge. Nothing was changed.");
        switch (action)
        {
            case "start":
                if (branch.SyncOperation is not null)
                    throw new CodingConflictException($"A {branch.SyncOperation} is already in progress; use continue or abort.");
                if (await engine.CurrentBranchAsync(root, cancellationToken) != $"refs/heads/{branch.BranchName}")
                    throw new CodingConflictException($"The worktree is not on {branch.BranchName}; run `git switch {branch.BranchName}` first.");
                var tree = await engine.CaptureTreeAsync(root, worktree.ServerPath, cancellationToken);
                if (tree.TreeSha != await engine.TreeOfAsync(root, await engine.HeadAsync(root, cancellationToken), cancellationToken))
                    throw new CodingUncommittedChangesException(
                        "There are uncommitted changes. Save them first with git_checkpoint action=save (and a message), then start the sync.");
                merge = strategy == "merge";
                outcome = await engine.StartSyncAsync(root, worktree.ServerAdministration, branch.BaseBranch, merge,
                    branch.BranchName, identity, cancellationToken);
                if (outcome.Status == "conflicts")
                    await Store.SetSyncOperationAsync(branch.OwnerUserId, branch.ConversationId, merge ? "merge" : "rebase", cancellationToken);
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
                await Store.SetSyncOperationAsync(branch.OwnerUserId, branch.ConversationId, null, cancellationToken);
                Notify(branch.OwnerUserId, branch.ConversationId);
                return new("aborted", [], "The sync was aborted; the branch is as it was before start.");
        }
        if (outcome.Status == "completed")
        {
            await Store.SetSyncOperationAsync(branch.OwnerUserId, branch.ConversationId, null, cancellationToken);
            await engine.ResetIndexAsync(root, cancellationToken);
            var head = await engine.HeadAsync(root, cancellationToken);
            var id = Guid.NewGuid();
            var reference = GitEngine.CheckpointRef(branch.ConversationId, id);
            await engine.CreateRefAsync(root, reference, head, cancellationToken);
            await Store.InsertCheckpointAsync(worktree.Branch.OwnerUserId, new(id, branch.ConversationId, CodingCheckpointKind.Sync, runId, runSequence, reference,
                head, await engine.TreeOfAsync(root, head, cancellationToken), $"Synced with {branch.BaseBranch}", 0, 0, 0, []),
                cancellationToken);
            outcome = outcome with
            {
                Message = $"{branch.BranchName} now contains {branch.BaseBranch}." + (outcome.Message is null ? "" : " " + outcome.Message)
            };
        }
        // An isolated member now contains its parent's branch: its next merge into it starts from there.
        if (outcome.Status is "completed" or "up_to_date") await RecordSyncedSourceAsync(worktree, branch, cancellationToken);
        Notify(branch.OwnerUserId, branch.ConversationId);
        return outcome;
    }

    /// <summary>
    /// The user's "Sync with base" (coding bar): the rebase <c>git_sync start</c> performs, outside any run. Checked and
    /// claimed under the conversation row lock like a rewind (idle, settled, Build mode), refused with uncommitted changes
    /// or while the agent's sync is unfinished. A clean rebase is recorded as a <c>sync</c> checkpoint without a run and the
    /// moved tip is handed to the upstream push queue (a rewrite: an open pull request is force-updated with a lease). A
    /// conflicting one is aborted (branch and files as before) and thrown as <see cref="CodingSyncConflictException"/>:
    /// resolving conflicts needs a turn. A rebase that fails for another reason is undone the same way and refused with
    /// git's diagnostic (<see cref="CodingConflictException"/>). Once claimed it runs to its end whatever the request does.
    /// </summary>
    internal async Task<CodingDirectSync> SyncWithBaseAsync(Guid ownerUserId, Guid conversationId, CancellationToken cancellationToken)
    {
        var branch = await RequireUserWorktreeAsync(ownerUserId, conversationId, "sync", cancellationToken);
        var claim = await ClaimIdleBuildConversationAsync(ownerUserId, conversationId, "sync", cancellationToken);
        try
        {
            branch = await RequireNoAgentSyncAsync(branch, "sync");
            var worktree = Worktree(branch);
            var agentName = await AgentNameAsync(ownerUserId, branch.AgentId, CancellationToken.None);
            GitSyncOutcome outcome;
            try
            {
                outcome = await SyncAsync(worktree, "start", "rebase", null, null, agentName, CancellationToken.None);
            }
            catch (CodingUncommittedChangesException)
            {
                throw new CodingConflictException(
                    "This conversation has uncommitted changes. Save a milestone in the Checkpoints pane (or send a message so the turn commits them), then sync.");
            }
            catch (GitOperationException failure)
            {
                // git refused or failed before any stop it could report as one (for example a file git does not track
                // stands where the base branch adds one): whatever it began is undone before the refusal.
                using (await gates.EnterAsync(conversationId, CancellationToken.None))
                    await engine.AbortSyncAsync(worktree.Root, worktree.ServerAdministration, merge: false, CancellationToken.None);
                throw SyncFailed(branch.BaseBranch, failure.Message);
            }
            if (outcome.Status == "conflicts")
            {
                await SyncAsync(worktree, "abort", null, null, null, agentName, CancellationToken.None);
                // A rebase that stopped without a conflicted file stopped for another reason, which git's message says.
                throw outcome.Conflicts.Count == 0
                    ? SyncFailed(branch.BaseBranch, outcome.Message ?? "git rebase stopped without naming a reason")
                    : new CodingSyncConflictException(outcome.Conflicts, branch.BaseBranch);
            }
            if (outcome.Status == "completed") await QueueMovedTipAsync(branch, CancellationToken.None);
            var (ahead, behind) = await engine.AheadBehindAsync(worktree.Root, $"refs/heads/{branch.BaseBranch}", CancellationToken.None);
            return new(outcome.Status == "completed" ? "synced" : "up_to_date", ahead, behind);
        }
        finally
        {
            await Store.ReleaseGitOperationAsync(ownerUserId, conversationId, claim);
        }
    }

    // The user's sync failed for a reason other than conflicts, after the rebase (if one began) was undone: a refusal
    // (409) that carries git's own words, because only they name the file or the cause.
    private static CodingConflictException SyncFailed(string baseBranch, string detail) => new(
        $"Syncing with {baseBranch} failed and nothing was changed: {TextBounds.BoundDiagnostic(detail, 600)} " +
        "If git names files that would be overwritten, move or delete them and sync again; otherwise ask the agent to sync, which can look into it in a turn.");

    /// <summary>
    /// The user's milestone (Checkpoints pane): the commit <c>git_checkpoint save</c> makes, outside any run, recorded as a
    /// <c>milestone</c> checkpoint without a run. Checked and claimed like the user's sync (idle, settled, Build mode); null
    /// when nothing changed since the last commit. The new tip is handed to the upstream push queue.
    /// </summary>
    internal async Task<CodingCheckpoint?> SaveUserMilestoneAsync(Guid ownerUserId, Guid conversationId, string label,
        CancellationToken cancellationToken)
    {
        var branch = await RequireUserWorktreeAsync(ownerUserId, conversationId, "save", cancellationToken);
        var claim = await ClaimIdleBuildConversationAsync(ownerUserId, conversationId, "save a milestone", cancellationToken);
        try
        {
            branch = await RequireNoAgentSyncAsync(branch, "save the milestone");
            var saved = await SaveMilestoneAsync(Worktree(branch), null, null, label,
                await AgentNameAsync(ownerUserId, branch.AgentId, CancellationToken.None), CancellationToken.None);
            if (saved is null) return null;
            await QueueMovedTipAsync(branch, CancellationToken.None);
            Notify(ownerUserId, conversationId);
            return saved;
        }
        finally
        {
            await Store.ReleaseGitOperationAsync(ownerUserId, conversationId, claim);
        }
    }

    // Under the claim (no run can change it now): a rebase or merge the agent's git_sync left in conflicts owns the
    // worktree until a turn continues or aborts it.
    private async Task<CodingBranch> RequireNoAgentSyncAsync(CodingBranch branch, string then)
    {
        branch = await Store.GetBranchAsync(branch.OwnerUserId, branch.ConversationId, CancellationToken.None) ?? branch;
        return branch.SyncOperation is null ? branch : throw new CodingConflictException(
            $"A {branch.SyncOperation} the agent started is still in progress in this conversation. Ask the agent to continue or abort it, then {then}.");
    }

    // The branch of a user action that writes the worktree outside a run (sync, milestone). A removed worktree is refused
    // as everywhere (409 worktree_removed); one never created is not created for this: no turn has worked in it yet.
    private async Task<CodingBranch> RequireUserWorktreeAsync(Guid ownerUserId, Guid conversationId, string operation,
        CancellationToken cancellationToken)
    {
        var branch = await Store.GetBranchAsync(ownerUserId, conversationId, cancellationToken);
        if (branch is { ConversationExists: true, WorktreeState: "pending" })
            throw new CodingConflictException(
                $"This conversation's worktree is not created yet, so there is nothing to {operation}. Send a message first: the first turn creates it.");
        return await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken);
    }

    // The claim of a user action that changes files or history outside a run, taken like a rewind's: under the
    // conversation row lock, with no active work, in Build mode (the effective one, which a run's tools would be refused
    // in: an isolated member follows its parents) and after the last turn settled. The caller releases it.
    private async Task<Guid> ClaimIdleBuildConversationAsync(Guid ownerUserId, Guid conversationId, string operation,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.BeginAsync(ownerUserId, cancellationToken);
        await CodingStore.LockIdleConversationAsync(ownerDb.Connection, ownerDb.Transaction, ownerUserId, conversationId, operation, cancellationToken);
        // Mode changes take this row lock too, so the mode read here holds until the claim is committed.
        if (await Store.FindCodingConversationAsync(ownerUserId, conversationId, cancellationToken) is { Mode: CodingMode.Plan })
            throw new CodingConflictException($"Plan mode changes no files or history, so it cannot {operation}. Switch to Build first.");
        RequireSettled(conversationId, operation);
        var claim = await CodingStore.ClaimGitOperationAsync(ownerDb.Connection, ownerDb.Transaction, ownerUserId, conversationId, cancellationToken);
        // Not cancellable (here and at the rewind's, redo's and edit's claims): a COMMIT cancelled while the server
        // commits it can leave the claim written with no caller to release it, which keeps the conversation busy until
        // a restart. Once the claim is decided, the request's cancellation no longer applies to it.
        await ownerDb.CommitAsync(CancellationToken.None);
        return claim;
    }

    /// <summary>
    /// Hands a branch tip that moved since the last hand-over to the upstream push queue (it only queues; the upstream
    /// worker pushes while the branch has an open pull request). Called when a run settles and after the user's own sync,
    /// milestone or parked-branch merge; a rewritten history is pushed with a lease.
    /// </summary>
    internal async Task QueueMovedTipAsync(CodingBranch branch, CancellationToken cancellationToken)
    {
        if (upstream is null || await UnnotifiedTipAsync(branch, cancellationToken) is not { } moved) return;
        await upstream.UpdateAfterTurnCommitAsync(branch.OwnerUserId, branch.ProjectId, branch.ConversationId, moved.Tip, moved.Rewritten,
            cancellationToken);
        await Store.SetNotifiedTipAsync(branch.OwnerUserId, branch.ConversationId, moved.Tip, cancellationToken);
    }

    internal async Task<string> AgentNameAsync(Guid ownerUserId, Guid agentId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("SELECT name FROM agents WHERE id = @id AND owner_user_id = @owner;", connection);
        command.Parameters.AddWithValue("id", agentId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string ?? "Agent";
    }

    // Guard and helpers ------------------------------------------------------------------------------

    internal async Task<IReadOnlyList<GitInvariantViolation>> CheckInvariantsAsync(CodingWorktree worktree,
        CancellationToken cancellationToken)
    {
        var branch = await Store.GetBranchAsync(worktree.Branch.OwnerUserId, worktree.ConversationId, cancellationToken) ?? worktree.Branch;
        var project = await MainCommitAsync(branch.OwnerUserId, branch.ProjectId, cancellationToken);
        return await engine.CheckInvariantsAsync(worktree.Root, worktree.ServerAdministration, branch.BranchName,
            branch.DefaultBranch, project, branch.SyncOperation, cancellationToken);
    }

    /// <summary>
    /// An isolated member's view of its source (parent's) branch between guard checks: the tip last seen there and when
    /// (database time). Held by the member's run session (CodingRunSession) for the source-branch guard rule.
    /// </summary>
    internal sealed class SourceWatch(string tip, DateTime at)
    {
        internal string Tip { get; set; } = tip;
        internal DateTime At { get; set; } = at;
    }

    /// <summary>The source branch's tip now, for an isolated member's run (null for any other conversation).</summary>
    internal async Task<SourceWatch?> WatchSourceAsync(CodingWorktree worktree, CancellationToken cancellationToken)
    {
        var branch = worktree.Branch;
        if (branch.SourceConversationId is null) return null;
        // The time first, then the tip: a move between the two is then inside the next interval, not before the watch.
        var (now, _) = await SourceActivityAsync(branch, null, cancellationToken);
        return await engine.ResolveAsync(worktree.Root, $"refs/heads/{branch.BaseBranch}^{{commit}}", cancellationToken) is { } tip
            ? new(tip, now) : null;
    }

    // The database time, and whether the source conversation worked since `since`: a run queued or running now, one that
    // overlapped the interval, or an open terminal (its row lives until the PTY's cleanup is confirmed).
    private async Task<(DateTime Now, bool Active)> SourceActivityAsync(CodingBranch member, DateTime? since,
        CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(member.OwnerUserId, cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT clock_timestamp(),
                EXISTS(SELECT 1 FROM runs r WHERE r.conversation_id=@source AND r.owner_user_id=@owner
                    AND (r.status IN ('queued','running') OR r.completed_at IS NULL OR r.completed_at >= @since))
                OR EXISTS(SELECT 1 FROM coding_terminals t WHERE t.conversation_id=@source AND t.owner_user_id=@owner);
            """, ownerDb.Connection);
        command.Parameters.AddWithValue("source", member.SourceConversationId!.Value);
        command.Parameters.AddWithValue("owner", member.OwnerUserId);
        command.Parameters.Add(new NpgsqlParameter("since", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = (object?)since ?? DateTime.UnixEpoch });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetDateTime(0), reader.GetBoolean(1));
    }

    private const string SourceBranchMoved = "source_branch_moved";

    /// <summary>
    /// The source-branch rule for an isolated member: its parent's branch moved since the last check
    /// to a commit of the member's own history (not back to an earlier tip of its own, a restore or rewind), while the parent
    /// conversation did not work at all in that interval (no run, no open terminal), and not by Harness (its reflog entry:
    /// every server move of a branch goes through GitEngine.MoveRefAsync, a user's redo of a rewind among them). Only the
    /// member's raw git (or another agent's, also not its parent's) can have done that: the parent's own writes need its run
    /// or terminal. While the branch stays moved the
    /// rule keeps reporting the tip it expects; once it is restored, or the parent moves on, the watch follows.
    /// </summary>
    private async Task<GitInvariantViolation?> SourceMovedAsync(CodingWorktree worktree, SourceWatch watch, CancellationToken cancellationToken)
    {
        var branch = worktree.Branch;
        // The time first (and the parent's activity up to it), then the tip: a parent move that lands between the two
        // belongs to the next interval, whose activity check then sees the parent's run.
        var (now, active) = await SourceActivityAsync(branch, watch.At, cancellationToken);
        var reference = $"refs/heads/{branch.BaseBranch}";
        var current = await engine.ResolveAsync(worktree.Root, reference + "^{commit}", cancellationToken);
        var previous = watch.Tip;
        if (current is null || current == previous) { watch.At = now; return null; }
        if (!active && !await engine.IsAncestorAsync(worktree.Root, current, previous, cancellationToken)
            && await engine.IsAncestorAsync(worktree.Root, current, "HEAD", cancellationToken)
            && !await engine.MovedByHarnessAsync(worktree.Root, reference, current, cancellationToken))
            return new(SourceBranchMoved,
                $"Your parent's branch {branch.BaseBranch} was moved from {previous[..12]} to {current[..12]}, a commit of your own branch. " +
                $"Only your parent changes its branch (it merges your work with git_sync source). Put it back with " +
                $"`git update-ref refs/heads/{branch.BaseBranch} {previous} {current}`.");
        (watch.Tip, watch.At) = (current, now);
        return null;
    }

    /// <summary>Runs the guard and records/resolves its diagnostics; returns the violations (never throws).</summary>
    internal async Task<IReadOnlyList<GitInvariantViolation>> GuardAsync(CodingWorktree worktree, Guid? runId,
        CancellationToken cancellationToken, SourceWatch? source = null)
    {
        try
        {
            var violations = await CheckInvariantsAsync(worktree, cancellationToken);
            if (source is not null && await SourceMovedAsync(worktree, source, cancellationToken) is { } moved)
                violations = [.. violations, moved];
            foreach (var violation in violations)
                await DiagnoseAsync(worktree.Branch, runId, "invariant_violation", violation.Code, violation.Message);
            // Without the run's watch (the conversation's state view) a moved source branch was not checked, so it is not settled.
            await Store.ResolveDiagnosticsAsync(worktree.Branch.OwnerUserId, worktree.Branch.ProjectId, worktree.ConversationId, ["invariant_violation"],
                [.. violations.Select(violation => violation.Code), .. source is null ? [SourceBranchMoved] : Array.Empty<string>()], cancellationToken);
            return violations;
        }
        catch (Exception failure) when (failure is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning(failure, "Coding invariant check failed for conversation {ConversationId}", worktree.ConversationId);
            return [];
        }
    }

    internal async Task<string?> MainCommitAsync(Guid ownerUserId, Guid projectId, CancellationToken cancellationToken)
    {
        await using var ownerDb = await Store.ScopeAsync(ownerUserId, cancellationToken);
        var connection = ownerDb.Connection;
        await using var command = new NpgsqlCommand("SELECT main_commit FROM projects WHERE id = @id AND owner_user_id = @owner;", connection);
        command.Parameters.AddWithValue("id", projectId);
        command.Parameters.AddWithValue("owner", ownerUserId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>
    /// The root that reads a conversation's checkpoints: its worktree while it has one (created on
    /// demand, as <see cref="RequireLiveBranchAsync"/>), else, once the worktree was removed
    /// (merged or abandoned branch), the project repository, whose checkpoint refs and objects
    /// outlive the worktree. Checkpoint reads are commit and tree reads, so both roots see the same
    /// objects.
    /// </summary>
    internal async Task<ExecRootDescriptor> CheckpointReadRootAsync(Guid ownerUserId, Guid conversationId,
        CancellationToken cancellationToken)
    {
        var branch = await Store.GetBranchAsync(ownerUserId, conversationId, cancellationToken);
        if (branch is null || !branch.ConversationExists) throw new KeyNotFoundException("Coding conversation was not found.");
        if (branch.WorktreeState is "removed" or "removing") return branch.ProjectRoot;
        return Worktree(await RequireLiveBranchAsync(ownerUserId, conversationId, cancellationToken)).Root;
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
            await Store.ResolveDiagnosticsAsync(branch.OwnerUserId, branch.ProjectId, branch.ConversationId, ["large_files_omitted"], null,
                CancellationToken.None);
            return;
        }
        if (tree.OmittedFiles.Count > 0)
            await DiagnoseAsync(branch, runId, "large_files_omitted", "untracked_over_limit",
                $"{tree.OmittedFiles.Count} untracked {(tree.OmittedFiles.Count == 1 ? "file above 5 MiB is" : "files above 5 MiB are")} left out of checkpoints and commits: " +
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

    /// <summary>Republishes the conversation's coding state (project diagnostics recorded a new analysis).</summary>
    internal void NotifyChanged(Guid ownerUserId, Guid conversationId) => Notify(ownerUserId, conversationId);

}

/// <summary>The user's sync: the branch was rebased onto its base (<c>synced</c>) or already contained it; counts are afterwards.</summary>
internal sealed record CodingDirectSync(string Status, int Ahead, int Behind);

/// <summary>git_sync start refused uncommitted changes; the user's sync says what a user does about them.</summary>
internal sealed class CodingUncommittedChangesException(string message) : CodingConflictException(message);

/// <summary>The user's sync met conflicts, which need a turn to resolve; the rebase was aborted and nothing was changed.</summary>
internal sealed class CodingSyncConflictException(IReadOnlyList<string> conflicts, string baseBranch) : CodingConflictException(
    $"Syncing with {baseBranch} conflicts in {conflicts.Count} {(conflicts.Count == 1 ? "file" : "files")}; nothing was changed. " +
    "Ask the agent to sync: it resolves the conflicts in a turn.")
{
    internal IReadOnlyList<string> Conflicts { get; } = conflicts;
}

internal sealed record CodingPlanConfirmation(IReadOnlySet<Guid> Jobs, IReadOnlySet<Guid> Terminals);

internal sealed class CodingRunningJobsException(IReadOnlyList<Guid> jobs, IReadOnlyList<Guid> terminals) : Exception(
    (jobs.Count > 0 && terminals.Count > 0 ? "Background commands and terminals of this conversation are"
        : jobs.Count > 0 ? "Background commands of this conversation are" : "Terminals of this conversation are") +
    " still running with write access; switching to Plan mode needs them stopped. " +
    "Retry with cancelRunning: true to " + (terminals.Count == 0 ? "cancel them" : jobs.Count == 0 ? "close them" : "cancel and close them") +
    " and switch.")
{
    internal IReadOnlyList<Guid> Jobs { get; } = jobs;
    internal IReadOnlyList<Guid> Terminals { get; } = terminals;
}
