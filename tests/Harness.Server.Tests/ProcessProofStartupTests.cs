using Xunit;

namespace Harness.Server.Tests;

public sealed class ProcessProofStartupTests
{
    [Fact]
    public void PriorLifetimeCacheIsReclaimedIdempotentlyWithoutTouchingOtherControlFiles()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Native proof tests require Linux.");
        var root = Path.Combine(Path.GetTempPath(), "harness-proof-cache", Guid.NewGuid().ToString("N"));
        var proofs = Path.Combine(root, "process-proofs");
        Directory.CreateDirectory(proofs);
        try
        {
            File.WriteAllText(Path.Combine(root, "token"), "owned fixture control token; not a cache");
            foreach (var bytes in new byte[][] { [], [0], [1] })
                File.WriteAllBytes(Path.Combine(proofs, Guid.NewGuid().ToString("N")), bytes);
            Assert.Equal(3, FileProcessOwner.InitializeProofRoot(proofs));
            Assert.Empty(Directory.EnumerateFileSystemEntries(proofs));
            Assert.Equal("owned fixture control token; not a cache", File.ReadAllText(Path.Combine(root, "token")));
            Assert.Equal(0, FileProcessOwner.InitializeProofRoot(proofs));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(proofs));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void OversizedPriorSetFailsBeforeDeletingAnyProof()
    {
        var root = Path.Combine(Path.GetTempPath(), "harness-proof-cache", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            for (var index = 0; index < 3; index++)
                File.WriteAllBytes(Path.Combine(root, Guid.NewGuid().ToString("N")), [1]);
            Assert.Throws<IOException>(() => FileProcessOwner.InitializeProofRoot(root, 2));
            Assert.Equal(3, Directory.EnumerateFiles(root).Count());
            Assert.Throws<ArgumentOutOfRangeException>(() => FileProcessOwner.InitializeProofRoot(root, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => FileProcessOwner.InitializeProofRoot(root, FileProcessOwner.MaximumPreviousProofs + 1));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("foreign_name")]
    [InlineData("directory")]
    [InlineData("symlink")]
    [InlineData("oversized")]
    [InlineData("invalid_byte")]
    public void InvalidCacheEntryRejectsWholeSetWithoutDeletingValidCacheOrFollowingLinks(string kind)
    {
        var root = Path.Combine(Path.GetTempPath(), "harness-proof-cache", Guid.NewGuid().ToString("N"));
        var proofs = Path.Combine(root, "process-proofs");
        Directory.CreateDirectory(proofs);
        var good = Path.Combine(proofs, Guid.NewGuid().ToString("N"));
        var invalid = Path.Combine(proofs, kind == "foreign_name" ? "unrelated.txt" : Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(root, "outside");
        try
        {
            File.WriteAllBytes(good, [1]);
            File.WriteAllBytes(outside, [7]);
            switch (kind)
            {
                case "directory": Directory.CreateDirectory(invalid); break;
                case "symlink": File.CreateSymbolicLink(invalid, outside); break;
                case "oversized": File.WriteAllBytes(invalid, [0, 1]); break;
                case "invalid_byte": File.WriteAllBytes(invalid, [7]); break;
                default: File.WriteAllBytes(invalid, [0]); break;
            }
            Assert.ThrowsAny<IOException>(() => FileProcessOwner.InitializeProofRoot(proofs));
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(good));
            Assert.Equal(new byte[] { 7 }, File.ReadAllBytes(outside));
            Assert.Equal(2, Directory.EnumerateFileSystemEntries(proofs).Count());
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void SymbolicProofRootIsRejectedWithoutChangingItsTarget()
    {
        var root = Path.Combine(Path.GetTempPath(), "harness-proof-cache", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var target = Path.Combine(root, "outside");
        Directory.CreateDirectory(target);
        var link = Path.Combine(root, "process-proofs");
        Directory.CreateSymbolicLink(link, target);
        try
        {
            var retained = Path.Combine(target, Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(retained, [1]);
            Assert.Throws<IOException>(() => FileProcessOwner.InitializeProofRoot(link));
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(retained));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
