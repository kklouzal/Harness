using Xunit;

namespace Harness.Server.Tests;

public sealed class LinuxDirectoryDurabilityTests
{
    [Fact]
    public void RealDirectorySyncPreservesEntriesAndRejectsNonDirectoryOrLinkTargets()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Throws<PlatformNotSupportedException>(() => LinuxDirectoryDurability.Synchronize("unused", "Fixture directory"));
            return;
        }
        var root = Directory.CreateTempSubdirectory("harness-directory-durability-").FullName;
        var file = Path.Combine(root, "owned-file");
        var link = Path.Combine(root, "directory-link");
        try
        {
            File.WriteAllText(file, "retained fixture");
            LinuxDirectoryDurability.Synchronize(root, "Fixture directory");
            Assert.Equal("retained fixture", File.ReadAllText(file));
            Directory.CreateSymbolicLink(link, root);
            LinuxDirectoryDurability.Synchronize(link, "Trusted fixture directory", noFollow: false);
            foreach (var path in new[] { file, link, Path.Combine(root, "missing") })
            {
                var failure = Assert.Throws<IOException>(() => LinuxDirectoryDurability.Synchronize(path, "Fixture directory"));
                Assert.Equal("Fixture directory could not be opened for durability.", failure.Message);
                Assert.IsType<System.ComponentModel.Win32Exception>(failure.InnerException);
            }
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            File.Delete(file);
            Directory.Delete(root);
        }
    }
}
