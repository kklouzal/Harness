using System.Text.Json;
using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using Xunit;

namespace Harness.Server.Tests;

[SupportedOSPlatform("linux")]
public sealed class CodexAuthenticationScopeStoreTests
{
    [Fact]
    public async Task DiagnosticInspectionIsExclusiveWithoutChangingAnUnresolvedJournal()
    {
        using var home = new ScopeHome();
        var store = home.Store();
        await using (var use = await store.AcquireUseAsync())
            await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => store.AcquireDiagnosticInspectionAsync());
        var attempt = await store.BeginLoginAsync();
        await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => store.AcquireDiagnosticInspectionAsync());
        await store.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Unresolved);
        var before = await File.ReadAllBytesAsync(store.FilePath);
        await using (var diagnostic = await store.AcquireDiagnosticInspectionAsync())
        {
            Assert.Null(diagnostic.KnownGeneration);
            await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => store.AcquireInspectionAsync());
            await Assert.ThrowsAsync<CodexDiagnosticCapacityException>(() => store.AcquireUseAsync());
            await Assert.ThrowsAsync<CodexLoginCapacityException>(() => store.BeginLoginAsync());
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(store.FilePath));
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => store.AcquireUseAsync());
        await using var status = await store.AcquireInspectionAsync();
        Assert.Null(status.KnownGeneration);
        Assert.False(File.Exists(Path.Combine(home.Path, "auth.json")));
    }

    [Fact]
    public async Task SuccessfulGenerationAndPendingMarkerPersistAcrossOrdinaryRestart()
    {
        using var home = new ScopeHome();
        var store = home.Store();
        Assert.Equal(0, await store.ReadGenerationAsync());
        var attempt = await store.BeginLoginAsync();
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => store.AcquireUseAsync());
        using (var pending = JsonDocument.Parse(await File.ReadAllBytesAsync(store.FilePath)))
            Assert.Equal(attempt.Id.ToString("D"), pending.RootElement.GetProperty("pending").GetString());
        await store.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Succeeded);
        Assert.Equal(1, await store.ReadGenerationAsync());
        Assert.Equal(1, await home.Store().ReadGenerationAsync());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.FilePath));
        Assert.False(File.Exists(Path.Combine(home.Path, "auth.json")));
    }

    [Fact]
    public async Task UnresolvedCancellationKeepsGenerationAndRequiresFreshQualifiedSuccess()
    {
        using var home = new ScopeHome();
        var store = home.Store();
        var attempt = await store.BeginLoginAsync();
        await store.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Unresolved);
        await using (var status = await store.AcquireInspectionAsync()) Assert.Null(status.KnownGeneration);
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => store.AcquireUseAsync());
        var restarted = home.Store();
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => restarted.ReadGenerationAsync());
        var recovery = await restarted.BeginLoginAsync();
        Assert.Equal(attempt.Id, recovery.PreviousPending);
        await restarted.CompleteLoginAsync(recovery, CodexAuthenticationOutcome.Unchanged);
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => restarted.ReadGenerationAsync());
        var verified = await restarted.BeginLoginAsync();
        await restarted.CompleteLoginAsync(verified, CodexAuthenticationOutcome.Succeeded);
        Assert.Equal(1, await restarted.ReadGenerationAsync());
    }

    [Fact]
    public async Task ProvenNoEffectRejectionRestoresOldGeneration()
    {
        using var home = new ScopeHome();
        var store = home.Store();
        var attempt = await store.BeginLoginAsync();
        await store.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Unchanged);
        Assert.Equal(0, await home.Store().ReadGenerationAsync());
    }

    [Fact]
    public async Task SharedNativeUsesRemainConcurrentAndExcludeCredentialMutation()
    {
        using var home = new ScopeHome();
        var store = home.Store();
        var first = await store.AcquireUseAsync();
        var second = await store.AcquireUseAsync();
        await Assert.ThrowsAsync<CodexLoginCapacityException>(() => store.BeginLoginAsync());
        await first.DisposeAsync();
        await Assert.ThrowsAsync<CodexLoginCapacityException>(() => store.BeginLoginAsync());
        await second.DisposeAsync();
        var attempt = await store.BeginLoginAsync();
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => store.AcquireUseAsync());
        await using (var readonlyStatus = await store.AcquireInspectionAsync()) Assert.Null(readonlyStatus.KnownGeneration);
        await store.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Unchanged);
        await using var resumed = await store.AcquireUseAsync();
    }

    [Theory]
    [InlineData("{\"version\":1,\"generation\":-1,\"pending\":null}")]
    [InlineData("{\"version\":2,\"generation\":0,\"pending\":null}")]
    [InlineData("{\"version\":1,\"generation\":0,\"pending\":null,\"generation\":1}")]
    [InlineData("{\"version\":1,\"generation\":0,\"pending\":\"not-a-guid\"}")]
    [InlineData("{\"version\":\"1\",\"generation\":0,\"pending\":null}")]
    [InlineData("{\"version\":null,\"generation\":0,\"pending\":null}")]
    [InlineData("{\"version\":1,\"generation\":\"0\",\"pending\":null}")]
    [InlineData("{\"version\":1,\"generation\":null,\"pending\":null}")]
    [InlineData("{\"version\":1,\"generation\":0,\"pending\":false}")]
    [InlineData("{\"version\":1,\"generation\":0}")]
    [InlineData("{\"version\":1,\"generation\":0,\"pending\":\"\\ud800\"}")]
    [InlineData("{\"version\":1,\"generation\":0,\"pending\":\"\\udc00\"}")]
    public async Task InvalidMetadataNeverBecomesReadyIdentity(string json)
    {
        using var home = new ScopeHome();
        var store = home.Store();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(store.FilePath)!,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await File.WriteAllTextAsync(store.FilePath, json);
        File.SetUnixFileMode(store.FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var failure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => store.ReadGenerationAsync());
        Assert.IsAssignableFrom<JsonException>(failure.InnerException);
        await File.WriteAllTextAsync(store.FilePath, "{\"version\":1,\"generation\":0,\"pending\":null}");
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => store.ReadGenerationAsync());
        await using var status = await store.AcquireInspectionAsync();
        Assert.Null(status.KnownGeneration);
    }

    [Fact]
    public async Task InvalidRawUtf8PendingIsNormalizedAsCorruptMetadata()
    {
        using var home = new ScopeHome();
        var store = home.Store();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(store.FilePath)!,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var bytes = new List<byte>(System.Text.Encoding.UTF8.GetBytes("{\"version\":1,\"generation\":0,\"pending\":\""));
        bytes.AddRange([0xed, 0xa0, 0x80]); // UTF-8 encoding of an invalid surrogate scalar.
        bytes.AddRange(System.Text.Encoding.UTF8.GetBytes("\"}"));
        await File.WriteAllBytesAsync(store.FilePath, bytes.ToArray());
        File.SetUnixFileMode(store.FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var failure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => store.ReadGenerationAsync());
        Assert.IsAssignableFrom<JsonException>(failure.InnerException);
        await using var status = await store.AcquireInspectionAsync();
        Assert.Null(status.KnownGeneration);
    }

    [Fact]
    public async Task FailedSuccessCommitRetainsDurablePendingRatherThanReadyOldEmail()
    {
        using var home = new ScopeHome();
        var store = home.Store();
        var attempt = await store.BeginLoginAsync();
        var directory = System.IO.Path.GetDirectoryName(store.FilePath)!;
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
                store.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Succeeded));
            await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => store.ReadGenerationAsync());
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var restarted = home.Store();
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => restarted.ReadGenerationAsync());
        await using var status = await restarted.AcquireInspectionAsync();
        Assert.Null(status.KnownGeneration);
    }

    [Fact]
    public async Task CompoundPostRenameSyncFailureKeepsPersistenceQuarantinedWithoutRollback()
    {
        using var home = new ScopeHome();
        var synchronization = 0;
        var syncFailure = new IOException("Injected directory sync failure.");
        var closeFailure = new IOException("Injected directory close failure.");
        var compound = new AggregateException(syncFailure, closeFailure);
        var store = home.Store(path =>
        {
            // BeginLogin performs two syncs. Fail the success publication's
            // post-rename boundary, leaving its visible bytes unconfirmed.
            if (++synchronization == 4) throw compound;
            LinuxDirectoryDurability.Synchronize(path, "Codex metadata directory");
        });
        var attempt = await store.BeginLoginAsync();
        var failure = await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            store.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Succeeded));
        Assert.Same(compound, failure.InnerException);
        Assert.Equal(new Exception[] { syncFailure, closeFailure }, compound.InnerExceptions);
        using (var visible = JsonDocument.Parse(await File.ReadAllBytesAsync(store.FilePath)))
        {
            Assert.Equal(1, visible.RootElement.GetProperty("generation").GetInt64());
            Assert.Equal(JsonValueKind.Null, visible.RootElement.GetProperty("pending").ValueKind);
        }
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() => store.ReadGenerationAsync());
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            store.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Unchanged));
        await using var status = await store.AcquireInspectionAsync();
        Assert.Null(status.KnownGeneration);
        Assert.Equal(4, synchronization);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(store.FilePath)!, "*.tmp"));
        Assert.False(File.Exists(Path.Combine(home.Path, "auth.json")));
    }

    // A home on setgid storage (or under a setgid TMPDIR) is 02700, and so was the .harness directory created in it:
    // every read failed as "could not be verified". The new directory is exactly 0700 and the inherited bit is accepted.
    [Fact]
    public async Task AHomeUnderASetgidParentPublishesAndReadsItsScope()
    {
        const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        var parent = Directory.CreateTempSubdirectory("harness-codex-setgid-");
        try
        {
            File.SetUnixFileMode(parent.FullName, owner | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.SetGroup);
            var home = Directory.CreateDirectory(System.IO.Path.Combine(parent.FullName, "home"), owner).FullName;
            Assert.Equal(owner | UnixFileMode.SetGroup, File.GetUnixFileMode(home));
            var settings = new CodexSettings("/unused/codex", home, CodexSettings.DefaultRequiredVersion);
            var store = new CodexAuthenticationScopeStore(settings);
            var attempt = await store.BeginLoginAsync();
            await store.CompleteLoginAsync(attempt, CodexAuthenticationOutcome.Succeeded);
            Assert.Equal(1, await new CodexAuthenticationScopeStore(settings).ReadGenerationAsync());
            Assert.Equal(owner, File.GetUnixFileMode(System.IO.Path.GetDirectoryName(store.FilePath)!));
        }
        finally { parent.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("fifo")]
    [InlineData("symlink")]
    [InlineData("directory")]
    [InlineData("public-parent")]
    public async Task LoadedMetadataRejectsUntrustedObjectBeforeRead(string kind)
    {
        using var home = new ScopeHome();
        var store = home.Store();
        var directory = System.IO.Path.GetDirectoryName(store.FilePath)!;
        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (kind == "fifo") Assert.Equal(0, MkFifo(store.FilePath, 0x180));
        else if (kind == "directory") Directory.CreateDirectory(store.FilePath);
        else
        {
            var target = System.IO.Path.Combine(home.Path, "owned-metadata.json");
            await File.WriteAllTextAsync(target, "{\"version\":1,\"generation\":9,\"pending\":null}");
            File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            if (kind == "symlink") File.CreateSymbolicLink(store.FilePath, target);
            else
            {
                File.Move(target, store.FilePath);
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
            }
        }
        await Assert.ThrowsAsync<CodexAppServerProtocolException>(() =>
            store.ReadGenerationAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        await using var statusInspection = await store.AcquireInspectionAsync();
        Assert.Null(statusInspection.KnownGeneration);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    [DllImport("libc", EntryPoint = "mkfifo", SetLastError = true, CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern int MkFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private sealed class ScopeHome : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("harness-codex-scope-").FullName;
        internal CodexAuthenticationScopeStore Store() => new(new("/unused/codex", Path, CodexSettings.DefaultRequiredVersion));
        internal CodexAuthenticationScopeStore Store(Action<string> synchronizeDirectory) =>
            new(new("/unused/codex", Path, CodexSettings.DefaultRequiredVersion), synchronizeDirectory);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
