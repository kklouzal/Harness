using Xunit;

namespace Harness.Server.Tests;

public sealed class ManagedAttachmentRetirementDirectoryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapturedPublicParentPruningNeverUnlinksARecreatedFile(bool recreated)
    {
        var workspace = Directory.CreateTempSubdirectory("harness-retirement-parent-");
        var relative = $"inbox/{Guid.NewGuid():D}/fixture.txt";
        var parent = Path.GetDirectoryName(Path.Combine(workspace.FullName, relative))!;
        try
        {
            Directory.CreateDirectory(parent);
            if (recreated) File.WriteAllText(Path.Combine(parent, "fixture.txt"), "Independent recreated copy");
            WorkspaceFileSystem.PruneEmptyFileParent(relative, workspace.FullName);
            Assert.Equal(recreated, Directory.Exists(parent));
            if (recreated) Assert.Equal("Independent recreated copy", File.ReadAllText(Path.Combine(parent, "fixture.txt")));
            WorkspaceFileSystem.PruneEmptyFileParent(relative, workspace.FullName); // Missing/retained is stable.
        }
        finally { workspace.Delete(recursive: true); }
    }

    // Under a setgid root (shared NFS/SMB storage, a setgid TMPDIR) mkdirat's 0700 becomes 02700. Retirement used to refuse
    // its own new directory, so retirements never settled. New directories are now exactly 0700, an existing 02700 one is
    // accepted unchanged, and any other extra bit is still refused.
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void RetirementDirectoriesUnderASetgidRootAreCreatedPrivateAndOnlyTheSetgidBitIsTolerated()
    {
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var root = Directory.CreateTempSubdirectory("harness-retirement-setgid-");
        try
        {
            File.SetUnixFileMode(root.FullName, owner | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherExecute | UnixFileMode.SetGroup);
            var retirements = Path.Combine(root.FullName, WorkspaceFileSystem.RetirementDirectoryName);
            var id = Guid.NewGuid();
            using (WorkspaceFileSystem.OpenRetirementDestination(root.FullName, id, "fixture.txt")) { }
            Assert.Equal(owner, File.GetUnixFileMode(retirements));
            Assert.Equal(owner, File.GetUnixFileMode(Path.Combine(retirements, id.ToString("D"))));

            // Left as 02700 by earlier code on such storage: accepted as it is.
            var inherited = Guid.NewGuid();
            var inheritedPath = Path.Combine(retirements, inherited.ToString("D"));
            Directory.CreateDirectory(inheritedPath);
            File.SetUnixFileMode(inheritedPath, owner | UnixFileMode.SetGroup);
            using (WorkspaceFileSystem.OpenRetirementDestination(root.FullName, inherited, "fixture.txt")) { }
            Assert.Equal(owner | UnixFileMode.SetGroup, File.GetUnixFileMode(inheritedPath));

            foreach (var refused in new[] { owner | UnixFileMode.GroupRead | UnixFileMode.GroupExecute, owner | UnixFileMode.StickyBit })
            {
                var other = Guid.NewGuid();
                var otherPath = Path.Combine(retirements, other.ToString("D"));
                Directory.CreateDirectory(otherPath);
                File.SetUnixFileMode(otherPath, refused);
                var failure = Assert.Throws<IOException>(() => WorkspaceFileSystem.OpenRetirementDestination(root.FullName, other, "fixture.txt"));
                Assert.Contains("mode 0700", failure.Message, StringComparison.Ordinal);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    // Capture on a filesystem that refuses rename flags (a remote project's share on NFS answers RENAME_NOREPLACE with
    // EINVAL): the original, file or directory, still moves into its quarantine, an entry already there is never
    // replaced, and an absent original is reported as absent.
    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task CaptureWhereRenameFlagsAreRefusedNeverReplacesTheQuarantinedEntry(string kind)
    {
        var root = Directory.CreateTempSubdirectory("harness-retirement-noflags-");
        var id = Guid.NewGuid();
        var relative = $"inbox/{id:D}/fixture.txt";
        var original = Path.Combine(root.FullName, "workspace", relative);
        var quarantined = Path.Combine(root.FullName, WorkspaceFileSystem.RetirementDirectoryName, id.ToString("D"), "fixture.txt");
        WorkspaceFileSystem.RenameForTesting.Value = WorkspaceFileSystem.RefuseRenameFlags;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(original)!);
            if (kind == "file") await File.WriteAllTextAsync(original, "managed copy");
            else Directory.CreateDirectory(original);
            using var destination = WorkspaceFileSystem.OpenRetirementDestination(root.FullName, id, "fixture.txt");
            using var source = WorkspaceFileSystem.OpenParent(Path.Combine(root.FullName, "workspace"), relative, createParents: false);

            await File.WriteAllTextAsync(quarantined, "already quarantined");
            var refused = Assert.ThrowsAny<IOException>(() => source.TryMoveTo(destination));
            Assert.Contains("(errno 17)", refused.Message, StringComparison.Ordinal);
            Assert.Equal("already quarantined", await File.ReadAllTextAsync(quarantined));
            Assert.True(source.EntryExists());

            File.Delete(quarantined);
            Assert.True(source.TryMoveTo(destination));
            Assert.False(source.EntryExists());
            Assert.True(destination.EntryExists());
            if (kind == "file") Assert.Equal("managed copy", await File.ReadAllTextAsync(quarantined));
            else Assert.True(Directory.Exists(quarantined));
            if (kind == "file") File.Delete(quarantined);
            else Directory.Delete(quarantined);
            Assert.False(source.TryMoveTo(destination));
            Assert.False(destination.EntryExists());
        }
        finally
        {
            WorkspaceFileSystem.RenameForTesting.Value = null;
            root.Delete(recursive: true);
        }
    }
}
