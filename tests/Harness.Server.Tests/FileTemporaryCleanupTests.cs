using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class FileTemporaryCleanupTests
{
    [Theory]
    [InlineData("directory")]
    [InlineData("fifo")]
    [InlineData("symlink")]
    [InlineData("regular")]
    public void ConfinedFileDescriptorRejectsNonRegularObjectsWithoutReadingOrBlocking(string kind)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "harness-file-types", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var path = Path.Combine(workspace, "target");
        try
        {
            switch (kind)
            {
                case "directory": Directory.CreateDirectory(path); break;
                case "fifo": Assert.Equal(0, Mkfifo(path, 0x180)); break; // 0600, owned fixture only.
                case "symlink": File.CreateSymbolicLink(path, "missing-owned-fixture"); break;
                case "regular": File.WriteAllText(path, "owned ordinary file"); break;
            }
            using var parent = WorkspaceFileSystem.OpenParent(workspace, "target", createParents: false);
            if (kind == "regular")
            {
                using var stream = parent.OpenFileForRead();
                using var reader = new StreamReader(stream);
                Assert.Equal("owned ordinary file", reader.ReadToEnd());
            }
            else
            {
                Assert.ThrowsAny<IOException>(() => { using var stream = parent.OpenFileForRead(); });
                Assert.True(Directory.Exists(path) || File.Exists(path) || kind == "symlink");
            }
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true, CharSet = CharSet.Ansi,
        BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Mkfifo(string path, uint mode);

    // Each fixture owns its own parent, so the publication staging sibling
    // (<parent>/.harness-staging) is private to that fixture.
    private static (string Parent, string Workspace, string Staging) NewFixture(string label)
    {
        var parent = Path.Combine(Path.GetTempPath(), label, Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(parent, "workspace");
        Directory.CreateDirectory(workspace);
        return (parent, workspace, Path.Combine(parent, WorkspaceFileSystem.PublicationStagingDirectoryName));
    }

    [Fact]
    public async Task SuccessfulPublicationConsumesStagingOwnershipAndNeverDeletesAReusedName()
    {
        var (parent, workspace, stagingPath) = NewFixture("harness-file-cleanup");
        var temporaryName = WorkspaceFileSystem.NewStagingName();
        var replacementPath = Path.Combine(stagingPath, temporaryName);
        var targetPath = Path.Combine(workspace, "published.txt");
        try
        {
            using var directory = WorkspaceFileSystem.OpenParent(workspace, "published.txt", createParents: false);
            using var staging = WorkspaceFileSystem.OpenPublicationStaging(workspace);
            await using (var stream = staging.CreateNewFile(temporaryName))
                await stream.WriteAsync(Encoding.UTF8.GetBytes("Published original payload"));
            directory.PublishFrom(staging, temporaryName, overwrite: false);
            await File.WriteAllTextAsync(replacementPath, "Another writer's independent artifact");
            WorkspaceFileSystem.CleanupTemporaryFile(staging, temporaryName, published: true);
            Assert.Equal("Published original payload", await File.ReadAllTextAsync(targetPath));
            Assert.Equal("Another writer's independent artifact", await File.ReadAllTextAsync(replacementPath));
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void PublicationStagingIsAPrivateSiblingOfTheRootAndRemovesOnlyAbandonedStagingFiles()
    {
        var (parent, workspace, stagingPath) = NewFixture("harness-file-staging");
        try
        {
            using (WorkspaceFileSystem.OpenPublicationStaging(workspace)) { }
            Assert.True(Directory.Exists(stagingPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(stagingPath) & (UnixFileMode)0x1ff);
            Assert.Empty(Directory.EnumerateFileSystemEntries(workspace));

            var abandoned = Path.Combine(stagingPath, WorkspaceFileSystem.NewStagingName());
            var recent = Path.Combine(stagingPath, WorkspaceFileSystem.NewStagingName());
            var foreign = Path.Combine(stagingPath, "not-a-staging-name.tmp");
            foreach (var path in new[] { abandoned, recent, foreign }) File.WriteAllText(path, "fixture");
            File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddDays(-2));
            File.SetLastWriteTimeUtc(foreign, DateTime.UtcNow.AddDays(-2));
            using (WorkspaceFileSystem.OpenPublicationStaging(workspace)) { }
            Assert.False(File.Exists(abandoned));
            Assert.True(File.Exists(recent));
            Assert.True(File.Exists(foreign));

            // A link or non-directory in place of the staging directory is refused, never followed.
            Directory.Delete(stagingPath, recursive: true);
            Directory.CreateSymbolicLink(stagingPath, workspace);
            Assert.ThrowsAny<IOException>(() => WorkspaceFileSystem.OpenPublicationStaging(workspace));
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    [Fact]
    public async Task PublicationAcrossMountsIsRefusedWithTheLayoutReason()
    {
        var shared = "/dev/shm";
        Assert.SkipWhen(!Directory.Exists(shared)
                        || new DriveInfo(shared).Name == new DriveInfo(Path.GetTempPath()).Name,
            "Needs /dev/shm and the temporary directory on different mounts.");
        var (parent, workspace, _) = NewFixture("harness-file-mounts");
        var otherParent = Path.Combine(shared, "harness-file-mounts", Guid.NewGuid().ToString("N"));
        var otherWorkspace = Path.Combine(otherParent, "workspace");
        Directory.CreateDirectory(otherWorkspace);
        try
        {
            using var directory = WorkspaceFileSystem.OpenParent(workspace, "published.txt", createParents: false);
            using var staging = WorkspaceFileSystem.OpenPublicationStaging(otherWorkspace);
            var temporaryName = WorkspaceFileSystem.NewStagingName();
            await using (var stream = staging.CreateNewFile(temporaryName))
                await stream.WriteAsync("payload"u8.ToArray());
            var refused = Assert.ThrowsAny<IOException>(() => directory.PublishFrom(staging, temporaryName, overwrite: false));
            Assert.True(WorkspaceFileSystem.IsCrossMountPublication(refused));
            Assert.Contains("not a supported storage layout", refused.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(workspace, "published.txt")));
            WorkspaceFileSystem.CleanupTemporaryFile(staging, temporaryName, refused);
        }
        finally
        {
            Directory.Delete(parent, recursive: true);
            Directory.Delete(otherParent, recursive: true);
        }
    }

    // A filesystem that refuses rename flags (a Linux NFS client answers RENAME_NOREPLACE with EINVAL): a new file is
    // still published from the staging directory without ever replacing an existing name (attachments, node_copy, the
    // .gitignore seed), and no temporary name is left behind.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task CreateOnlyPublicationNeverReplacesWhereRenameFlagsAreRefused()
    {
        var (parent, workspace, stagingPath) = NewFixture("harness-file-noflags");
        var target = Path.Combine(workspace, "nested", "new.txt");
        WorkspaceFileSystem.RenameForTesting.Value = WorkspaceFileSystem.RefuseRenameFlags;
        try
        {
            using (var created = await WorkspaceFileSystem.CreateNewFileAsync("nested/new.txt", workspace, "first"u8.ToArray(),
                       CancellationToken.None))
                created.Commit();
            Assert.Equal("first", await File.ReadAllTextAsync(target));
            var refused = await Assert.ThrowsAnyAsync<IOException>(() => WorkspaceFileSystem.CreateNewFileAsync(
                "nested/new.txt", workspace, "second"u8.ToArray(), CancellationToken.None));
            Assert.Contains("(errno 17)", refused.Message, StringComparison.Ordinal);
            Assert.Equal("first", await File.ReadAllTextAsync(target));
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingPath));

            var local = Path.Combine(parent, "payload");
            await File.WriteAllTextAsync(local, "second");
            Assert.Null(await NodeRunSession.PublishToWorkspaceAsync(local, "nested/copied.txt", null, workspace, CancellationToken.None));
            Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(workspace, "nested", "copied.txt")));
            // A name that appears after node_copy's check is refused at the publication itself, never replaced.
            Assert.Contains("already exists", await NodeRunSession.PublishToWorkspaceAsync(local, "nested/new.txt", null, workspace,
                CancellationToken.None), StringComparison.Ordinal);
            var raced = await NodeRunSession.PublishToWorkspaceAsync(local, "nested/raced.txt", null, workspace, CancellationToken.None,
                beforePublish: () => File.WriteAllTextAsync(Path.Combine(workspace, "nested", "raced.txt"), "racer"));
            Assert.Contains("appeared on Harness", raced, StringComparison.Ordinal);
            Assert.Equal("racer", await File.ReadAllTextAsync(Path.Combine(workspace, "nested", "raced.txt")));
            Assert.Equal("first", await File.ReadAllTextAsync(target));
            Assert.Equal(["copied.txt", "new.txt", "raced.txt"],
                Directory.EnumerateFileSystemEntries(Path.Combine(workspace, "nested")).Select(Path.GetFileName).Order());

            var agent = Guid.NewGuid();
            var agentPath = Path.Combine(workspace, agent.ToString("D"));
            using (var agentWorkspace = WorkspaceFileSystem.OpenAgentWorkspace(workspace, agent))
            {
                agentWorkspace.EnsureNewFile(".gitignore", "/.tmp/\n"u8, agentPath);
                agentWorkspace.EnsureNewFile(".gitignore", "replaced\n"u8, agentPath);
            }
            Assert.Equal([".gitignore"], Directory.EnumerateFileSystemEntries(agentPath).Select(Path.GetFileName));
            Assert.Equal("/.tmp/\n", await File.ReadAllTextAsync(Path.Combine(agentPath, ".gitignore")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingPath));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(workspace, WorkspaceFileSystem.PublicationStagingDirectoryName)));
        }
        finally
        {
            WorkspaceFileSystem.RenameForTesting.Value = null;
            Directory.Delete(parent, recursive: true);
        }
    }

    // node_copy publishes what it copied and reports: a workspace writer (any sandboxed command) that replaces every
    // name it can see in the destination directory just before publication cannot change the published bytes, because
    // the copy is prepared in the publication staging beside the root, not in that directory.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task NodeCopyPublishesTheCopiedBytesWhateverAWorkspaceWriterDoes(bool replace)
    {
        var (parent, workspace, stagingPath) = NewFixture("harness-node-copy");
        var directory = Path.Combine(workspace, "inbox");
        var target = Path.Combine(directory, "copy.txt");
        var local = Path.Combine(parent, "payload");
        var copied = "bytes the receipt reports"u8.ToArray();
        await File.WriteAllBytesAsync(local, copied);
        string? expected = null;
        if (replace)
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(target, "before");
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            expected = Convert.ToHexString(SHA256.HashData("before"u8)).ToLowerInvariant();
        }
        var substituted = new List<string>();
        var staged = false;
        try
        {
            var conflict = await NodeRunSession.PublishToWorkspaceAsync(local, "inbox/copy.txt", expected, workspace,
                CancellationToken.None, beforePublish: async () =>
                {
                    foreach (var file in Directory.EnumerateFiles(directory).Where(file => file != target).ToArray())
                    {
                        // Same length, different regular inode and bytes.
                        File.Delete(file);
                        await File.WriteAllBytesAsync(file, Enumerable.Repeat((byte)'!', copied.Length).ToArray());
                        substituted.Add(Path.GetFileName(file));
                    }
                    staged = Directory.Exists(stagingPath) && Directory.EnumerateFiles(stagingPath)
                        .Any(file => File.ReadAllBytes(file).AsSpan().SequenceEqual(copied));
                });
            Assert.Null(conflict);
            Assert.Equal(copied, await File.ReadAllBytesAsync(target));
            Assert.Empty(substituted);
            Assert.True(staged, "The copy was not prepared in the publication staging.");
            Assert.Equal(["copy.txt"], Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName));
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingPath));
            if (replace)
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                    File.GetUnixFileMode(target) & (UnixFileMode)0x1ff);
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    // node_copy replaces a destination only while it is still the file it hashed against expected_sha256: a workspace writer
    // that writes it in place (same length), replaces it or removes it during the copy gets a file_changed conflict and keeps
    // what it did. Before, the publication renamed the copy over that write.
    [Theory]
    [InlineData("rewritten")]
    [InlineData("replaced")]
    [InlineData("removed")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task NodeCopyReplacementKeepsAWriteMadeDuringTheCopy(string write)
    {
        var (parent, workspace, stagingPath) = NewFixture("harness-node-copy-race");
        var directory = Path.Combine(workspace, "inbox");
        var target = Path.Combine(directory, "copy.txt");
        var local = Path.Combine(parent, "payload");
        await File.WriteAllTextAsync(local, "copied bytes");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(target, "before");
        var expected = Convert.ToHexString(SHA256.HashData("before"u8)).ToLowerInvariant();
        try
        {
            var conflict = await NodeRunSession.PublishToWorkspaceAsync(local, "inbox/copy.txt", expected, workspace,
                CancellationToken.None, beforePublish: async () =>
                {
                    switch (write)
                    {
                        case "rewritten":
                            await using (var stream = new FileStream(target, FileMode.Open, FileAccess.Write))
                                await stream.WriteAsync("racer!"u8.ToArray());
                            break;
                        case "replaced":
                            await File.WriteAllTextAsync(target + ".new", "racer!");
                            File.Move(target + ".new", target, overwrite: true);
                            break;
                        default: File.Delete(target); break;
                    }
                });
            Assert.Contains("changed on Harness while it was being copied", conflict, StringComparison.Ordinal);
            if (write == "removed") Assert.False(File.Exists(target));
            else Assert.Equal("racer!", await File.ReadAllTextAsync(target));
            Assert.Equal(write == "removed" ? Array.Empty<string>() : new[] { "copy.txt" }, Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName));
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingPath));
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    // The .gitignore seed of an agent workspace is prepared in the publication staging too: the only name that ever
    // appears in the workspace is .gitignore itself (inotify sees every create and rename there, in order).
    [Fact]
    public async Task GitIgnoreSeedNeverStagesInTheWorkspace()
    {
        // The owner root is the fixture's workspace, so the agent workspace's staging sibling is beneath it.
        var (parent, workspace, _) = NewFixture("harness-seed");
        var stagingPath = Path.Combine(workspace, WorkspaceFileSystem.PublicationStagingDirectoryName);
        var agent = Guid.NewGuid();
        var agentPath = Path.Combine(workspace, agent.ToString("D"));
        Directory.CreateDirectory(agentPath);
        try
        {
            var names = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var sentinel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var watcher = new FileSystemWatcher(agentPath) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName };
            watcher.Created += (_, change) =>
            {
                names.Enqueue(change.Name!);
                if (change.Name == "sentinel") sentinel.TrySetResult();
            };
            watcher.Renamed += (_, change) => { names.Enqueue(change.OldName!); names.Enqueue(change.Name!); };
            watcher.Deleted += (_, change) => names.Enqueue(change.Name!);
            watcher.EnableRaisingEvents = true;
            using (var agentWorkspace = WorkspaceFileSystem.OpenAgentWorkspace(workspace, agent))
                agentWorkspace.EnsureNewFile(".gitignore", "/.tmp/\n"u8, agentPath);
            await File.WriteAllTextAsync(Path.Combine(agentPath, "sentinel"), "");
            await sentinel.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal([".gitignore", "sentinel"], names);
            Assert.Equal("/.tmp/\n", await File.ReadAllTextAsync(Path.Combine(agentPath, ".gitignore")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(stagingPath));
        }
        finally { Directory.Delete(parent, recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CleanupFailureIsExplicitWithoutRecursiveDeletionOrHidingCancellation(bool edit, bool cancel)
    {
        var (parent, workspace, stagingPath) = NewFixture("harness-file-cleanup");
        using var cancellation = new CancellationTokenSource();
        var target = Path.Combine(workspace, "result.txt");
        string? temporary = null;
        var original = Encoding.UTF8.GetBytes("original content");
        try
        {
            if (edit) await File.WriteAllBytesAsync(target, original);
            Task ReplaceStagedArtifact()
            {
                // The staged file lives only in the protected staging sibling. This
                // trusted fixture (not a sandboxed writer) makes its cleanup fail by
                // putting a non-empty directory at that name, then fails the operation.
                Assert.Empty(Directory.EnumerateFiles(workspace, "*.tmp", SearchOption.AllDirectories));
                temporary = Assert.Single(Directory.EnumerateFiles(stagingPath));
                File.Delete(temporary);
                Directory.CreateDirectory(temporary);
                File.WriteAllText(Path.Combine(temporary, "retained.txt"), "owned adversarial fixture; do not recursively erase during cleanup");
                if (cancel)
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException("Original fixture cancellation", cancellation.Token);
                }
                throw new IOException("Original fixture publication failure");
            }
            async Task Act()
            {
                if (edit)
                    _ = await FileTools.EditAsync(new("result.txt", [new("original", "changed")],
                        Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant(), true),
                        workspace, cancellation.Token, ReplaceStagedArtifact);
                else
                    _ = await FileTools.CreateAsync(new("result.txt", "new payload"),
                        workspace, cancellation.Token, ReplaceStagedArtifact);
            }
            Exception failure;
            if (cancel)
            {
                var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(Act);
                Assert.Equal(cancellation.Token, cancelled.CancellationToken);
                failure = cancelled;
            }
            else failure = await Assert.ThrowsAsync<IOException>(Act);
            Assert.Contains("cleanup", failure.Message, StringComparison.Ordinal);
            Assert.Contains("no rollback", failure.Message, StringComparison.Ordinal);
            var cause = Assert.IsType<AggregateException>(failure.InnerException);
            Assert.Equal(2, cause.InnerExceptions.Count);
            Assert.NotNull(temporary);
            Assert.True(Directory.Exists(temporary));
            Assert.True(File.Exists(Path.Combine(temporary!, "retained.txt")));
            if (edit) Assert.Equal(original, await File.ReadAllBytesAsync(target));
            else Assert.False(File.Exists(target) || Directory.Exists(target));
        }
        finally { Directory.Delete(parent, recursive: true); }
    }
}
