using System.Runtime.Versioning;
using Harness.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The server's remote-project code path against a real storage-mount helper and real NFS/SMB
/// shares: ProjectStorage and StorageHelperClient mount and probe, then GitEngine sets the project
/// up on the share through the sandboxed git runner, applies the probed git configuration and
/// creates a conversation worktree; after the unmount the tree gate refuses git. It runs only
/// inside scripts/test-storage-helper, which provides the helper, the shares and these variables;
/// otherwise it is skipped.
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class RemoteStorageEndToEndTests
{
    private static string? Variable(string name) => Environment.GetEnvironmentVariable(name);

    public static TheoryData<string> Kinds => new() { "nfs", "smb" };

    // The retirement steps on any separate mount at the project directory, for a host without the share fixtures: run in a
    // container with a tmpfs mounted at users/<TestWorkspaces.Owner>/projects/<HARNESS_TEST_PROJECT_MOUNT_PROJECT> beneath
    // HARNESS_TEST_PROJECT_MOUNT_WORKSPACES. Skipped otherwise.
    [Fact]
    public async Task AManagedCopyOnAProjectMountIsRetiredOnThatMount()
    {
        var workspaces = Variable("HARNESS_TEST_PROJECT_MOUNT_WORKSPACES");
        Assert.SkipWhen(workspaces is null, "Needs a project directory that is its own mount (HARNESS_TEST_PROJECT_MOUNT_*).");
        var project = Guid.Parse(Variable("HARNESS_TEST_PROJECT_MOUNT_PROJECT")!);
        var conversation = Guid.NewGuid();
        var settings = TestWorkspaces.Create(workspaces!);
        var worktree = settings.OwnerPath(TestWorkspaces.Owner, ExecutionRootLayout.ProjectsDirectory, project.ToString("D"),
            ExecutionRootLayout.WorktreesDirectory, conversation.ToString("D"));
        Directory.CreateDirectory(worktree);
        await RetiresAManagedCopyOnTheShareAsync(settings, TestWorkspaces.Owner, Guid.NewGuid(), project, conversation, worktree,
            TestContext.Current.CancellationToken);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task ProjectIsCreatedOnTheShareThroughTheServerCodePath(string kind)
    {
        var workspaces = Variable("HARNESS_TEST_STORAGE_E2E_WORKSPACES");
        Assert.SkipWhen(workspaces is null, "Runs inside scripts/test-storage-helper (real helper and shares).");
        var token = TestContext.Current.CancellationToken;
        var settings = new ProjectStorageSettings(Variable("HARNESS_TEST_STORAGE_E2E_SOCKET")!, Variable("HARNESS_TEST_STORAGE_E2E_TOKEN")!,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30));
        var credentials = new ProjectStorageCredentialStore(Path.Combine(Path.GetTempPath(), "e2e-credentials-" + Guid.NewGuid().ToString("N")));
        using var client = new StorageHelperClient(settings);
        var storage = new ProjectStorage(client, credentials, settings, new EveryLocation(), TimeProvider.System, NullLogger<ProjectStorage>.Instance);
        var engine = new GitEngine(new GitRunnerClient(new TestOwnerRuntimes(new ManagedGitRuntime(TestWorkspaces.Create(workspaces!)))), TimeProvider.System, storage);
        var owner = TestWorkspaces.Owner;
        Directory.CreateDirectory(Path.Combine(workspaces!, WorkspaceSettings.UsersDirectory, owner.ToString("D")));
        var project = Guid.NewGuid();
        var agent = Guid.NewGuid();
        var remote = kind == "nfs"
            ? new RemoteStorageSettings("nfs", Variable("HARNESS_TEST_STORAGE_E2E_NFS_SERVER")!, Export: "/")
            : new RemoteStorageSettings("smb", Variable("HARNESS_TEST_STORAGE_E2E_SMB_SERVER")!, Share: "code");
        // The project gets its own empty subdirectory on the share (created through a preparation
        // mount of the share root), as a project needs an empty share directory.
        var subdirectory = "e2e-" + project.ToString("N")[..12];
        var preparation = Guid.NewGuid();
        if (kind == "smb")
            foreach (var id in new[] { preparation, project })
                await credentials.UpdateAsync(id, new("replace", "harnesssmb", Variable("HARNESS_TEST_STORAGE_E2E_SMB_PASSWORD")!), token);
        await storage.EnsureMountedAsync(owner, preparation, remote, token);
        Directory.CreateDirectory(Path.Combine(workspaces!, WorkspaceSettings.UsersDirectory, owner.ToString("D"), ExecutionRootLayout.ProjectsDirectory, preparation.ToString("D"), subdirectory));
        await storage.UnmountAsync(owner, preparation, removeMountPoint: true, token);
        remote = remote with { Subdirectory = subdirectory };

        try
        {
            var status = await storage.EnsureMountedAsync(owner, project, remote, token);
            Assert.True(status.IsOnline, status.Reason);
            var report = await storage.CheckGitCompatibilityAsync(owner, project, token);
            Assert.True(report.Supported, report.RefusalReason);
            Assert.Equal(kind == "nfs" ? "true" : "false", report.GitConfig["core.filemode"]);

            var root = ExecRootDescriptor.Project(TestWorkspaces.Owner, agent, project);
            await engine.InitializeRepositoryAsync(root, "main", token);
            await engine.ApplyStorageConfigAsync(root, report.GitConfig, token);
            var main = await engine.CreateInitialCommitAsync(root, "main", "Initialize", token);
            var conversation = Guid.NewGuid();
            await engine.AddWorktreeAsync(root, conversation, "harness/e2e", main, token);
            var worktree = ExecRootDescriptor.Worktree(TestWorkspaces.Owner, agent, project, conversation, CodingMode.Build);
            var serverWorktree = Path.Combine(workspaces!, WorkspaceSettings.UsersDirectory, owner.ToString("D"),
                ExecutionRootLayout.WorktreeRelativePath(project, conversation));
            await File.WriteAllTextAsync(Path.Combine(serverWorktree, "hello.txt"), "on the share\n", token);
            var tree = await engine.CaptureTreeAsync(worktree, serverWorktree, token);
            Assert.Matches("^[0-9a-f]{40}$", tree.TreeSha);
            await RetiresAManagedCopyOnTheShareAsync(TestWorkspaces.Create(workspaces!), owner, agent, project, conversation, serverWorktree, token);
            await PublishesNewFilesOnTheShareAsync(serverWorktree, token);
            if (kind == "nfs") await SeesAnotherMountsChangesFromTheServerAsync(storage, owner, workspaces!, project, remote, serverWorktree, token);
            var filemode = await engine.RunAsync(root, ["config", "--get", "core.filemode"], token: token);
            Assert.Equal(report.GitConfig["core.filemode"], System.Text.Encoding.UTF8.GetString(filemode.Stdout).Trim());
            Assert.Equal("succeeded", (await engine.RunAsync(root, ["fsck", "--no-progress"], token: token)).Status);

            await storage.UnmountAsync(owner, project, removeMountPoint: false, token);
            await Assert.ThrowsAsync<ProjectStorageOfflineException>(() => engine.RunAsync(root, ["status"], token: token));
        }
        finally
        {
            await storage.UnmountAsync(owner, project, removeMountPoint: true, CancellationToken.None);
        }
    }

    // A managed attachment copy in a worktree on the share: a rename into the managed root's quarantine crosses mounts (EXDEV),
    // so its quarantine is the share's own worktrees/.harness-retirements, where capture, the byte proof and cleanup work.
    // ManagedAttachmentRetirementPostgreSqlTests cover the journal around these steps.
    private static async Task RetiresAManagedCopyOnTheShareAsync(WorkspaceSettings settings, Guid owner, Guid agent, Guid project,
        Guid conversation, string serverWorktree, CancellationToken token)
    {
        var bytes = "managed copy on the share 🌄\n"u8.ToArray();
        var id = Guid.NewGuid();
        var copy = new ManagedAttachmentRetirement(id, owner, agent, conversation, $".harness/inbox/{id:D}/note.txt", "note.txt",
            bytes.Length, System.Security.Cryptography.SHA256.HashData(bytes), null, null, null);
        Directory.CreateDirectory(Path.Combine(serverWorktree, ".harness", "inbox", id.ToString("D")));
        await File.WriteAllBytesAsync(Path.Combine(serverWorktree, copy.WorkspacePath), bytes, token);
        using (var source = WorkspaceFileSystem.OpenParent(serverWorktree, copy.WorkspacePath, createParents: false))
        {
            using (var local = WorkspaceFileSystem.OpenRetirementDestination(settings.ManagedRootPath, id, copy.FileName))
                Assert.True(WorkspaceFileSystem.IsCrossMountPublication(Assert.ThrowsAny<IOException>(() => source.TryMoveTo(local))));
            using var quarantines = RetirementQuarantines.Open(settings, copy, project);
            Assert.Equal($"users/{owner:D}/projects/{project:D}/worktrees/.harness-retirements/{id:D}/note.txt", quarantines.Path);
            Assert.True(source.TryMoveTo(quarantines.CaptureTarget(source)));
            Assert.False(source.EntryExists());
            var held = Assert.NotNull(quarantines.Holding());
            Assert.Equal(quarantines.Path, held.Path);
            await using (var stream = held.Directory.OpenFileForRead())
                Assert.True(await ManagedAttachmentRetirements.MatchesSavedBytesAsync(stream, bytes.Length, copy.Sha256, token));
            Assert.True(held.Directory.TryDeleteFile(copy.FileName));
            Assert.True(quarantines.TryRemove());
        }
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(serverWorktree)!, ".harness-retirements", id.ToString("D"))));
        Assert.False(Directory.Exists(Path.Combine(settings.ManagedRootPath, ".harness-retirements", id.ToString("D"))));
    }

    // Create-only publication into a worktree on the share, from the staging directory beside the worktrees (attachments,
    // file_create, node_copy). A Linux NFS client refuses RENAME_NOREPLACE (EINVAL), so on NFS this is the hard-link path;
    // none may replace an existing file.
    private static async Task PublishesNewFilesOnTheShareAsync(string serverWorktree, CancellationToken token)
    {
        var directory = Path.Combine(serverWorktree, "published");
        using (var published = await WorkspaceFileSystem.CreateNewFileAsync("published/new.txt", serverWorktree, "first"u8.ToArray(), token))
            published.Commit();
        var refused = await Assert.ThrowsAnyAsync<IOException>(() =>
            WorkspaceFileSystem.CreateNewFileAsync("published/new.txt", serverWorktree, "second"u8.ToArray(), token));
        Assert.Contains("(errno 17)", refused.Message, StringComparison.Ordinal);
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(directory, "new.txt"), token));

        var created = await FileTools.CreateAsync(new("published/tool.txt", "from file_create"), serverWorktree, token);
        Assert.Equal(("success", "created"), (created.Outcome, created.Operation));
        Assert.Equal("from file_create", await File.ReadAllTextAsync(Path.Combine(directory, "tool.txt"), token));

        var local = Path.Combine(Path.GetTempPath(), $"harness-e2e-node-copy-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(local, "from node_copy", token);
        try
        {
            Assert.Null(await NodeRunSession.PublishToWorkspaceAsync(local, "published/copied.txt", null, serverWorktree, token));
            // A name that appears after node_copy's check is refused at the publication itself.
            Assert.Contains("appeared on Harness", await NodeRunSession.PublishToWorkspaceAsync(local, "published/raced.txt", null,
                serverWorktree, token, beforePublish: () => File.WriteAllTextAsync(Path.Combine(directory, "raced.txt"), "racer", token)),
                StringComparison.Ordinal);
        }
        finally { File.Delete(local); }
        Assert.Equal("from node_copy", await File.ReadAllTextAsync(Path.Combine(directory, "copied.txt"), token));
        Assert.Equal("racer", await File.ReadAllTextAsync(Path.Combine(directory, "raced.txt"), token));
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(directory, "new.txt"), token));
        Assert.Equal(["copied.txt", "new.txt", "raced.txt", "tool.txt"],
            Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).Order());
        Assert.Empty(Directory.EnumerateFileSystemEntries(
            Path.Combine(Path.GetDirectoryName(serverWorktree)!, WorkspaceFileSystem.PublicationStagingDirectoryName)));
    }

    // What releasing a capture intent and node_copy's identity re-check rely on (ManagedAttachmentRetirements.Capture): a
    // revalidated directory shows an entry, and an identity shows a write, that another mount of the share made. The observer
    // is an NFSv3 mount of the same directory (the fixture's NFSv4 root is its /export), with its own caches; the project's
    // NFSv4.2 mount makes the changes.
    private static async Task SeesAnotherMountsChangesFromTheServerAsync(ProjectStorage storage, Guid owner, string workspaces,
        Guid project, RemoteStorageSettings remote, string serverWorktree, CancellationToken token)
    {
        var observer = Guid.NewGuid();
        var projects = Path.Combine(workspaces, WorkspaceSettings.UsersDirectory, owner.ToString("D"), ExecutionRootLayout.ProjectsDirectory);
        var observed = Path.Combine(projects, observer.ToString("D"), Path.GetRelativePath(Path.Combine(projects, project.ToString("D")), serverWorktree));
        Directory.CreateDirectory(Path.Combine(serverWorktree, "observed"));
        await File.WriteAllTextAsync(Path.Combine(serverWorktree, "observed", "written.txt"), "before", token);
        try
        {
            Assert.True((await storage.EnsureMountedAsync(owner, observer, remote with { Export = "/export", Options = ["vers=3"] }, token)).IsOnline);
            using var created = WorkspaceFileSystem.OpenParent(observed, "observed/created.txt", createParents: false);
            Assert.False(created.EntryExists());
            await File.WriteAllTextAsync(Path.Combine(serverWorktree, "observed", "created.txt"), "made by the other mount", token);
            created.Revalidate();
            Assert.True(created.EntryExists());

            using var written = WorkspaceFileSystem.OpenParent(observed, "observed/written.txt", createParents: false);
            var before = written.Identity();
            await using (var writer = new FileStream(Path.Combine(serverWorktree, "observed", "written.txt"), FileMode.Open, FileAccess.Write))
                await writer.WriteAsync("after!"u8.ToArray(), token);
            Assert.NotEqual(before, written.Identity());
        }
        finally { await storage.UnmountAsync(owner, observer, removeMountPoint: true, CancellationToken.None); }
    }

    // The helper and shares are the subject here; approval is covered by ProjectStorageTests and RemoteRootPostgreSqlTests.
    private sealed class EveryLocation : IRemoteRootApprovals
    {
        public Task<IReadOnlyList<RemoteStorageLocation>> RootsAsync(Guid owner, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RemoteStorageLocation>>([
                new(RemoteStorageKind.Nfs, RemoteStorageValidation.NormalizeServer(Variable("HARNESS_TEST_STORAGE_E2E_NFS_SERVER") ?? "nfs.invalid", out _), "/", ""),
                new(RemoteStorageKind.Smb, RemoteStorageValidation.NormalizeServer(Variable("HARNESS_TEST_STORAGE_E2E_SMB_SERVER") ?? "smb.invalid", out _), "code", "")]);
    }
}
