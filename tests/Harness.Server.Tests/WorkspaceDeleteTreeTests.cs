using System.Runtime.InteropServices;
using System.Text;
using Xunit;

namespace Harness.Server.Tests;

[Trait("Category", "Linux")]
public sealed class WorkspaceDeleteTreeTests
{
    // A read-only directory refuses unlink of its own entries; DeleteTree must still remove it.
    [Fact]
    public void DeleteTreeRemovesNestedReadOnlyDirectories()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Path.Combine(Path.GetTempPath(), "harness-deltree-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var agent = Guid.NewGuid();
            string target;
            using (var workspace = WorkspaceFileSystem.OpenAgentWorkspace(root, agent))
            {
                var agentRoot = Path.Combine(root, agent.ToString("D"));
                target = Path.Combine(agentRoot, "tree");
                // tree/ro/sub/file, with ro and sub read-only (0555) and a read-only file.
                Directory.CreateDirectory(Path.Combine(target, "ro", "sub"));
                File.WriteAllText(Path.Combine(target, "ro", "sub", "file"), "x");
                File.WriteAllText(Path.Combine(target, "ro", "top.txt"), "y");
                File.SetUnixFileMode(Path.Combine(target, "ro", "sub", "file"), UnixFileMode.UserRead);
                File.SetUnixFileMode(Path.Combine(target, "ro", "sub"),
                    UnixFileMode.UserRead | UnixFileMode.UserExecute);
                File.SetUnixFileMode(Path.Combine(target, "ro"),
                    UnixFileMode.UserRead | UnixFileMode.UserExecute);

                workspace.DeleteTree("tree");
            }
            Assert.False(Directory.Exists(target));
        }
        finally
        {
            // Restore writability so the test's own cleanup can remove any leftovers.
            foreach (var directory in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(root, recursive: true);
        }
    }

    // Legal on Linux and not UTF-8: .NET reads both as "caf\uFFFD…", which names nothing.
    private static readonly byte[] LegacyFile = [.. "caf"u8, 0xE9, .. ".txt"u8], LegacyDirectory = [0xFF, .. "dir"u8];

    [Fact]
    public void TreesWithNamesThatAreNotUtf8AreDeletedWhole()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("harness-deltree-").FullName;
        try
        {
            var tree = Directory.CreateDirectory(Path.Combine(root, "owner", "tree")).FullName;
            Assert.Equal(0, mkdir(Under(tree, LegacyDirectory), 0x1ed));
            CreateRaw(Under(tree, [.. LegacyDirectory, .. "/"u8, .. LegacyFile]), "x");
            CreateRaw(Under(tree, LegacyFile), "y");

            // An account purge uses the first, everything else the second.
            Assert.True(WorkspaceFileSystem.DeleteOwnTreeAt(tree));
            Assert.False(Directory.Exists(tree));

            Directory.CreateDirectory(tree);
            CreateRaw(Under(tree, LegacyFile), "y");
            WorkspaceFileSystem.DeleteTreeAt(tree);
            Assert.False(Directory.Exists(tree));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // A test suite that checks permission errors leaves such directories behind.
    [Theory]
    [InlineData(UnixFileMode.None)]
    [InlineData(UnixFileMode.UserWrite | UnixFileMode.UserExecute)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite)]
    public void TreesWithDirectoriesClosedToTheirOwnerAreDeleted(UnixFileMode mode)
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("harness-deltree-").FullName;
        try
        {
            var closed = Directory.CreateDirectory(Path.Combine(root, "tree", "sub", "closed")).FullName;
            File.WriteAllText(Path.Combine(closed, "file"), "x");
            File.SetUnixFileMode(closed, mode);

            WorkspaceFileSystem.DeleteTreeAt(Path.Combine(root, "tree"));

            Assert.False(Directory.Exists(Path.Combine(root, "tree")));
        }
        finally
        {
            foreach (var directory in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ImportCopiesNamesThatAreNotUtf8()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("harness-import-").FullName;
        try
        {
            var agent = Guid.NewGuid();
            var source = Directory.CreateDirectory(Path.Combine(root, agent.ToString("D"))).FullName;
            var destination = Directory.CreateDirectory(Path.Combine(root, "destination")).FullName;
            Assert.Equal(0, mkdir(Under(source, LegacyDirectory), 0x1ed));
            CreateRaw(Under(source, [.. LegacyDirectory, .. "/"u8, .. LegacyFile]), "kept");

            var copied = ProjectImport.Copy(root, agent, ".", destination, TestContext.Current.CancellationToken);

            Assert.Equal((1L, 1L, 4L), (copied.Files, copied.Directories, copied.Bytes));
            Assert.Equal(0, access(Under(destination, [.. LegacyDirectory, .. "/"u8, .. LegacyFile]), 0));
        }
        finally { WorkspaceFileSystem.DeleteTreeAt(root); }
    }

    // A command can put a FIFO where a device job's log is resumed; opening it for writing waited for a reader forever.
    [Fact]
    public async Task ResumingALogRefusesAFifoInsteadOfWaitingForItsReader()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("harness-log-").FullName;
        try
        {
            using var workspace = WorkspaceFileSystem.OpenAgentWorkspace(root, Guid.NewGuid());
            using (var log = workspace.OpenOrAppendFile("job.log")) log.Write("one "u8);
            using (var log = workspace.OpenOrAppendFile("job.log")) log.Write("two"u8);
            using (var log = workspace.OpenFileForRead("job.log"))
            using (var reader = new StreamReader(log)) Assert.Equal("one two", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));

            var parent = Directory.GetDirectories(root).Single();
            Assert.Equal(0, mkfifo(Under(parent, "fifo.log"u8), 0x180));
            var opened = Task.Run(() => { using var stream = workspace.OpenOrAppendFile("fifo.log"); });
            await Assert.ThrowsAnyAsync<IOException>(() => opened.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static byte[] Under(string directory, ReadOnlySpan<byte> name) => [.. Encoding.UTF8.GetBytes(directory), (byte)'/', .. name, 0];

    private static void CreateRaw(byte[] path, string content)
    {
        var descriptor = creat(path, 0x1a4);
        Assert.True(descriptor >= 0);
        using var handle = new Microsoft.Win32.SafeHandles.SafeFileHandle(descriptor, ownsHandle: true);
        RandomAccess.Write(handle, Encoding.UTF8.GetBytes(content), 0);
    }

    [DllImport("libc")] private static extern int mkdir(byte[] path, uint mode);
    [DllImport("libc")] private static extern int creat(byte[] path, uint mode);
    [DllImport("libc")] private static extern int access(byte[] path, int mode);
    [DllImport("libc")] private static extern int mkfifo(byte[] path, uint mode);
}
