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

    [Fact]
    public async Task SuccessfulPublicationConsumesStagingOwnershipAndNeverDeletesAReusedName()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "harness-file-cleanup", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        var temporaryName = $".harness-{Guid.NewGuid():N}.tmp";
        var replacementPath = Path.Combine(workspace, temporaryName);
        var targetPath = Path.Combine(workspace, "published.txt");
        try
        {
            using var directory = WorkspaceFileSystem.OpenParent(workspace, "published.txt", createParents: false);
            await using (var staging = directory.CreateNewFile(temporaryName))
                await staging.WriteAsync(Encoding.UTF8.GetBytes("Published original payload"));
            directory.Publish(temporaryName, overwrite: false);
            await File.WriteAllTextAsync(replacementPath, "Another writer's independent artifact");
            WorkspaceFileSystem.CleanupTemporaryFile(directory, temporaryName, published: true);
            Assert.Equal("Published original payload", await File.ReadAllTextAsync(targetPath));
            Assert.Equal("Another writer's independent artifact", await File.ReadAllTextAsync(replacementPath));
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CleanupFailureIsExplicitWithoutRecursiveDeletionOrHidingCancellation(bool edit, bool cancel)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "harness-file-cleanup", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        using var cancellation = new CancellationTokenSource();
        var target = Path.Combine(workspace, "result.txt");
        string? temporary = null;
        var original = Encoding.UTF8.GetBytes("original content");
        try
        {
            if (edit) await File.WriteAllBytesAsync(target, original);
            Task ReplaceStagedArtifact()
            {
                temporary = Assert.Single(Directory.EnumerateFiles(workspace, ".harness-*.tmp"));
                File.Delete(temporary);
                Directory.CreateDirectory(temporary);
                File.WriteAllText(Path.Combine(temporary, "retained.txt"), "owned adversarial fixture; do not recursively erase during cleanup");
                if (cancel)
                {
                    cancellation.Cancel();
                    throw new OperationCanceledException("Original fixture cancellation", cancellation.Token);
                }
                return Task.CompletedTask;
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
        finally { Directory.Delete(workspace, recursive: true); }
    }
}
