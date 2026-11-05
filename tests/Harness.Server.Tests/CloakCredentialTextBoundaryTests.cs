using System.Text.Json;
using System.Runtime.Versioning;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakCredentialTextBoundaryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MalformedCredentialTextIsRejectedBeforeAnyCanonicalWrite(bool malformedUnicode)
    {
        var token = "bot.part.sec" + (malformedUnicode ? '\ud800' : '\0') + "ret";
        var root = Directory.CreateTempSubdirectory("harness-cloak-token-").FullName;
        var account = Account();
        var store = Store(root);
        try
        {
            Assert.False(CloakChannelAdapter.ValidTokenShape(token));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                store.WriteAsync(account, token, new("bot", "Bot"), CancellationToken.None));
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally { Directory.Delete(root); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorruptStoredEncodingOrNulCannotBecomeAuthenticatedShapeOrPublicCredentialBytes(bool malformedEncoding)
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-token-read-").FullName;
        var account = Account();
        var directory = Path.Combine(root, account.StateNamespace.ToString("N"), account.Id.ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "token");
        try
        {
            await File.WriteAllBytesAsync(path, malformedEncoding
                ? [(byte)'b', 0xff, (byte)'t', (byte)'.', (byte)'p', (byte)'.', (byte)'s']
                : "bot.part.sec\0ret"u8.ToArray());
            var error = await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => Store(root).ReadTokenAsync(account, CancellationToken.None));
            Assert.DoesNotContain("sec", error.Message, StringComparison.Ordinal);
            Assert.Null(error.InnerException);
        }
        finally { File.Delete(path); Directory.Delete(directory); Directory.Delete(Path.GetDirectoryName(directory)!); Directory.Delete(root); }
    }

    private static ChannelAccountContext Account() => new(Guid.NewGuid(), Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActualOversizedCredentialAndIdentityFilesCannotAllocateUnboundedMetadata(bool identity)
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-bounded-read-").FullName;
        var account = Account();
        var directory = Path.Combine(root, account.StateNamespace.ToString("N"), account.Id.ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, identity ? "identity.json" : "token");
        try
        {
            await File.WriteAllBytesAsync(path, new byte[(identity ? 16384 : 8192) + 1]);
            if (identity)
                await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => Store(root).ReadIdentityAsync(account, CancellationToken.None));
            else
                await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => Store(root).ReadTokenAsync(account, CancellationToken.None));
        }
        finally { File.Delete(path); Directory.Delete(directory); Directory.Delete(Path.GetDirectoryName(directory)!); Directory.Delete(root); }
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task CredentialPublicationClosesPrivateFilesBeforeRenameAndConfirmsEachParent()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Managed credential directory durability is a Linux contract.");
        var root = Directory.CreateTempSubdirectory("harness-cloak-publication-").FullName;
        var account = Account();
        var published = new List<string>();
        var confirmed = new List<string>();
        var store = Store(root, path =>
        {
            LinuxDirectoryDurability.Synchronize(path, "Cloak fixture directory");
            if (published.Count > confirmed.Count)
            {
                Assert.Equal(Path.GetDirectoryName(published[^1]), path);
                Assert.True(File.Exists(published[^1]));
                confirmed.Add(published[^1]);
            }
        }, (source, target) =>
        {
            // A second exclusive open proves the producer has closed before
            // publication; source mode is private before any canonical name.
            using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(source));
            File.Move(source, target, overwrite: true);
            published.Add(target);
        }, File.Delete);
        try
        {
            await store.WriteAsync(account, "bot.part.fixture", new("bot", "Bot"), default);
            Assert.Equal(new[] { "token", "identity.json" }, published.Select(Path.GetFileName));
            Assert.Equal(published, confirmed);
            Assert.Equal("bot.part.fixture", await store.ReadTokenAsync(account, default));
            Assert.Equal(new CloakStoredIdentity("bot", "Bot"), await store.ReadIdentityAsync(account, default));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(store.KeystorePath(account))!, "*.tmp"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task AbsentOrJustClearedCredentialsReadAsNotStored()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-absent-").FullName;
        var account = Account();
        var store = Store(root);
        try
        {
            // No account directory at all, then a directory whose files were cleared.
            Assert.Null(await store.ReadTokenAsync(account, default));
            Assert.Null(await store.ReadIdentityAsync(account, default));
            await store.WriteAsync(account, "bot.part.fixture", new("bot", "Bot"), default);
            // What ClearToken (managed PID 1 only) and a deleted identity leave behind.
            var directory = Path.GetDirectoryName(store.KeystorePath(account))!;
            File.Delete(Path.Combine(directory, "token"));
            Assert.Null(await store.ReadTokenAsync(account, default));
            Assert.Equal(new CloakStoredIdentity("bot", "Bot"), await store.ReadIdentityAsync(account, default));
            File.Delete(Path.Combine(directory, "identity.json"));
            Assert.Null(await store.ReadIdentityAsync(account, default));
            // A path that is not a readable file is unavailable, never "not stored".
            Directory.CreateDirectory(Path.Combine(directory, "token"));
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() => store.ReadTokenAsync(account, default));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task FailedPostRenameSyncReportsPartialPublicationWithoutRollbackOrReplay()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Managed credential directory durability is a Linux contract.");
        var root = Directory.CreateTempSubdirectory("harness-cloak-partial-publish-").FullName;
        var account = Account();
        var publications = 0;
        var failSync = true;
        var injected = new IOException("Injected post-rename sync failure.");
        var store = Store(root, path =>
        {
            if (publications > 0 && failSync) throw injected;
            LinuxDirectoryDurability.Synchronize(path, "Cloak fixture directory");
        }, (source, target) => { File.Move(source, target, overwrite: true); publications++; }, File.Delete);
        try
        {
            var failure = await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                store.WriteAsync(account, "bot.part.fixture", new("bot", "Bot"), default));
            Assert.Same(injected, failure.InnerException);
            var directory = Path.GetDirectoryName(store.KeystorePath(account))!;
            Assert.Equal("bot.part.fixture", await File.ReadAllTextAsync(Path.Combine(directory, "token")));
            Assert.False(File.Exists(Path.Combine(directory, "identity.json")));
            Assert.Empty(Directory.EnumerateFiles(directory, "*.tmp"));
            var inspectionFailure = await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                store.ReadTokenAsync(account, default));
            Assert.Same(injected, inspectionFailure.InnerException);
            failSync = false;
            Assert.Equal("bot.part.fixture", await store.ReadTokenAsync(account, default));
            Assert.Null(await store.ReadIdentityAsync(account, default));
            Assert.Equal(1, publications);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task FailedPublicationAndTemporaryCleanupPreserveBothFailuresAndTheExactArtifact()
    {
        var root = Directory.CreateTempSubdirectory("harness-cloak-publication-cleanup-").FullName;
        var account = Account();
        var primary = new IOException("Injected credential rename failure.");
        var cleanup = new IOException("Injected temporary unlink failure.");
        string? temporary = null;
        var store = Store(root, path =>
        {
            if (OperatingSystem.IsLinux()) LinuxDirectoryDurability.Synchronize(path, "Cloak fixture directory");
        }, (source, _) => { temporary = source; throw primary; }, _ => throw cleanup);
        try
        {
            var failure = await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                store.WriteAsync(account, "bot.part.fixture", new("bot", "Bot"), default));
            var compound = Assert.IsType<AggregateException>(failure.InnerException);
            Assert.Equal(new Exception[] { primary, cleanup }, compound.InnerExceptions);
            Assert.NotNull(temporary);
            Assert.True(File.Exists(temporary));
            Assert.Equal("bot.part.fixture", await File.ReadAllTextAsync(temporary));
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(temporary)!, "token")));
            Assert.Equal(temporary, Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName(temporary)!, "*.tmp")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task InterruptedColdBootstrapReconfirmsEveryAncestorBeforeAnyCredentialPublication()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Managed credential directory durability is a Linux contract.");
        var root = Directory.CreateTempSubdirectory("harness-cloak-cold-ancestors-").FullName;
        var state = Path.Combine(root, "new", "nested", "state");
        var account = Account();
        var accountDirectory = Path.Combine(state, account.StateNamespace.ToString("N"), account.Id.ToString("N"));
        var owner = Path.GetDirectoryName(accountDirectory)!;
        var syncs = new List<(string Path, bool NoFollow)>();
        var publications = 0;
        var failFirst = true;
        var fault = new IOException("Injected cold-bootstrap sync failure.");
        Action<string, bool> synchronize = (path, noFollow) =>
        {
            syncs.Add((path, noFollow));
            if (failFirst) { failFirst = false; throw fault; }
            LinuxDirectoryDurability.Synchronize(path, "Cloak fixture directory", noFollow);
        };
        Action<string, string> publish = (source, target) =>
        {
            Assert.Contains((accountDirectory, true), syncs);
            Assert.Contains((owner, true), syncs);
            for (string? path = state; path is not null; path = Path.GetDirectoryName(path))
                Assert.Contains((path, false), syncs);
            File.Move(source, target, overwrite: true);
            publications++;
        };
        try
        {
            var failure = await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                Store(state, synchronize, publish, File.Delete).WriteAsync(account, "bot.part.fixture", new("bot", "Bot"), default));
            Assert.Same(fault, failure.InnerException);
            Assert.True(Directory.Exists(accountDirectory));
            Assert.Empty(Directory.EnumerateFiles(accountDirectory));
            Assert.Equal(0, publications);
            syncs.Clear();
            // A fresh owner cannot treat existing visible directories as a
            // successful previous sync or skip their configured ancestors.
            var restarted = Store(state, synchronize, publish, File.Delete);
            await restarted.WriteAsync(account, "bot.part.fixture", new("bot", "Bot"), default);
            Assert.Equal(2, publications);
            Assert.Equal("bot.part.fixture", await restarted.ReadTokenAsync(account, default));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    [SupportedOSPlatform("linux")]
    public async Task ConfiguredStateLinkRemainsSupportedWhilePrivateOwnerLinksRejectBeforeMutation()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Managed credential directory durability is a Linux contract.");
        var root = Directory.CreateTempSubdirectory("harness-cloak-directory-links-").FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "configured-target")).FullName;
        var link = Path.Combine(root, "configured-link");
        Directory.CreateSymbolicLink(link, target);
        var account = Account();
        try
        {
            await Store(link).WriteAsync(account, "bot.part.fixture", new("bot", "Bot"), default);
            Assert.Equal("bot.part.fixture", await Store(link).ReadTokenAsync(account, default));
            var rejected = Account();
            var foreign = Directory.CreateDirectory(Path.Combine(root, "foreign-private-target")).FullName;
            File.SetUnixFileMode(foreign, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
            Directory.CreateSymbolicLink(Path.Combine(target, rejected.StateNamespace.ToString("N")), foreign);
            await Assert.ThrowsAsync<ChannelAuthenticationUnavailableException>(() =>
                Store(link).WriteAsync(rejected, "bot.part.fixture", new("bot", "Bot"), default));
            Assert.Empty(Directory.EnumerateFileSystemEntries(foreign));
            Assert.True((File.GetUnixFileMode(foreign) & UnixFileMode.GroupRead) != 0);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static CloakCredentialStore Store(string root) => new(new CloakAdapterSettings(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Channels:Cloak:StatePath"] = root }).Build()));

    private static CloakCredentialStore Store(string root, Action<string> synchronizeDirectory,
        Action<string, string> publishFile, Action<string> removeFile) => new(new CloakAdapterSettings(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Channels:Cloak:StatePath"] = root }).Build()), (path, _) => synchronizeDirectory(path), publishFile, removeFile);

    private static CloakCredentialStore Store(string root, Action<string, bool> synchronizeDirectory,
        Action<string, string> publishFile, Action<string> removeFile) => new(new CloakAdapterSettings(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Channels:Cloak:StatePath"] = root }).Build()), synchronizeDirectory, publishFile, removeFile);
}
