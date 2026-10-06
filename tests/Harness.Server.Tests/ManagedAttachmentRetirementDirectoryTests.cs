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
}
