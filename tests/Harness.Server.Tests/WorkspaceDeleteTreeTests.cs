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
}
