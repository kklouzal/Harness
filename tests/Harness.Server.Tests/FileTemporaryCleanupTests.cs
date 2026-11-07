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
    // still published without ever replacing an existing name, from the staging directory and from a temporary name in
    // the destination's own directory, and no temporary name is left behind.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task CreateOnlyPublicationNeverReplacesWhereRenameFlagsAreRefused()
    {
        var (parent, workspace, stagingPath) = NewFixture("harness-file-noflags");
        var target = Path.Combine(workspace, "nested", "new.txt");
        WorkspaceFileSystem.RenameFlagsUnsupportedForTesting.Value = true;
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

            using var directory = WorkspaceFileSystem.OpenParent(workspace, "nested/new.txt", createParents: false);
            await using (var stream = directory.CreateNewFile("prepared.tmp")) await stream.WriteAsync("second"u8.ToArray());
            var inPlace = Assert.ThrowsAny<IOException>(() => directory.Publish("prepared.tmp", "new.txt", overwrite: false));
            Assert.Contains("(errno 17)", inPlace.Message, StringComparison.Ordinal);
            Assert.Equal("first", await File.ReadAllTextAsync(target));
            directory.Publish("prepared.tmp", "other.txt", overwrite: false);
            Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(workspace, "nested", "other.txt")));
            Assert.Equal(["new.txt", "other.txt"],
                Directory.EnumerateFileSystemEntries(Path.Combine(workspace, "nested")).Select(Path.GetFileName).Order());

            var agent = Guid.NewGuid();
            using (var agentWorkspace = WorkspaceFileSystem.OpenAgentWorkspace(workspace, agent))
            {
                agentWorkspace.EnsureNewFile(".gitignore", "/.tmp/\n"u8);
                agentWorkspace.EnsureNewFile(".gitignore", "replaced\n"u8);
            }
            var agentPath = Path.Combine(workspace, agent.ToString("D"));
            Assert.Equal([".gitignore"], Directory.EnumerateFileSystemEntries(agentPath).Select(Path.GetFileName));
            Assert.Equal("/.tmp/\n", await File.ReadAllTextAsync(Path.Combine(agentPath, ".gitignore")));
        }
        finally
        {
            WorkspaceFileSystem.RenameFlagsUnsupportedForTesting.Value = false;
            Directory.Delete(parent, recursive: true);
        }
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
