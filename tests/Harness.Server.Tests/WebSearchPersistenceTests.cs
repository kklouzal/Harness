using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class WebSearchPersistenceTests
{
    private const string FixtureKey = "PRIVATE_FIXTURE_KEY";
    private const string FixtureQuery = "PRIVATE_FIXTURE_QUERY";

    [Fact]
    public async Task PrivateFileCloseAndVisibleCommitPrecedeDurabilityAcknowledgement()
    {
        using var fixture = new DirectoryFixture();
        var order = new List<string>();
        var renamed = false;
        var store = fixture.Store((path, noFollow) =>
        {
            if (renamed) Assert.Equal("invalidated", order[^1]);
            LinuxDirectoryDurability.Synchronize(path, "Web Search fixture directory", noFollow);
        }, (source, target) =>
        {
            using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None)) { }
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(source));
            File.Move(source, target, overwrite: true);
            order.Add("renamed");
            renamed = true;
        });
        var saved = await store.UpdateAsync(Replace(), default, () => order.Add("invalidated"));
        Assert.Equal(new[] { "renamed", "invalidated" }, order);
        Assert.True(saved.KeyConfigured);
        Assert.DoesNotContain(FixtureKey, JsonSerializer.Serialize(saved), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(fixture.Root, "*.tmp"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(fixture.Root));
    }

    [Fact]
    public async Task FailedPostRenameConfirmationCommitsInvalidationButRequiresExplicitReadConfirmation()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Linux directory persistence boundary.");
        using var fixture = new DirectoryFixture();
        var renamed = false;
        var invalidations = 0;
        var failSync = true;
        var injected = new IOException(FixtureKey + " " + FixtureQuery);
        var store = fixture.Store((path, noFollow) =>
        {
            if (renamed && failSync) throw injected;
            LinuxDirectoryDurability.Synchronize(path, "Web Search fixture directory", noFollow);
        }, (source, target) => { File.Move(source, target, overwrite: true); renamed = true; });
        var failure = await Assert.ThrowsAsync<WebSearchException>(() =>
            store.UpdateAsync(Replace(), default, () => invalidations++));
        Assert.Same(injected, failure.InnerException);
        AssertPrivate(failure);
        Assert.Equal(1, invalidations);
        using var visible = JsonDocument.Parse(await File.ReadAllBytesAsync(fixture.FilePath));
        var revision = visible.RootElement.GetProperty("revision").GetGuid();
        Assert.Equal(FixtureKey, visible.RootElement.GetProperty("apiKey").GetString());
        AssertPrivate(await Assert.ThrowsAsync<WebSearchException>(() => store.ReadAsync(default)));
        failSync = false;
        var confirmed = await store.ReadAsync(default);
        Assert.Equal(revision, confirmed.Revision);
        Assert.Equal(FixtureKey, confirmed.Key);
        Assert.Equal(1, invalidations);
        Assert.Equal("settings_conflict", (await Assert.ThrowsAsync<WebSearchException>(() =>
            store.UpdateAsync(Replace(), default))).Code);
    }

    [Fact]
    public async Task KeyRemovalStaysRemovedAfterAVisibleButUnconfirmedReplacement()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Linux directory persistence boundary.");
        using var fixture = new DirectoryFixture();
        var publications = 0;
        var failSync = false;
        var store = fixture.Store((path, noFollow) =>
        {
            if (failSync && publications == 2) throw new IOException("Injected retirement sync failure.");
            LinuxDirectoryDurability.Synchronize(path, "Web Search fixture directory", noFollow);
        }, (source, target) => { File.Move(source, target, overwrite: true); publications++; });
        var saved = await store.UpdateAsync(Replace(), default);
        failSync = true;
        await Assert.ThrowsAsync<WebSearchException>(() => store.UpdateAsync(new(saved.Revision, false, "moderate", "US", "en", "remove"), default));
        using (var visible = JsonDocument.Parse(await File.ReadAllBytesAsync(fixture.FilePath)))
            Assert.Equal(JsonValueKind.Null, visible.RootElement.GetProperty("apiKey").ValueKind);
        failSync = false;
        var confirmed = await store.ReadAsync(default);
        Assert.Null(confirmed.Key);
        Assert.False(confirmed.Preferences.Enabled);
        Assert.Equal(2, publications);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompoundPublicationAndCleanupFailureRetainsBothPrivateCauses(bool cleanupSync)
    {
        Assert.SkipWhen(cleanupSync && !OperatingSystem.IsLinux(), "Linux cleanup sync boundary.");
        using var fixture = new DirectoryFixture();
        var primary = new IOException(FixtureKey + " rename failure");
        var cleanup = new IOException(FixtureQuery + " cleanup failure");
        var cleaning = false;
        string? temporary = null;
        var store = fixture.Store((path, noFollow) =>
        {
            if (cleaning) throw cleanup;
            LinuxDirectoryDurability.Synchronize(path, "Web Search fixture directory", noFollow);
        }, (source, _) => { temporary = source; throw primary; }, path =>
        {
            cleaning = true;
            if (!cleanupSync) throw cleanup;
            File.Delete(path);
        });
        var failure = await Assert.ThrowsAsync<WebSearchException>(() => store.UpdateAsync(Replace(), default));
        var compound = Assert.IsType<AggregateException>(failure.InnerException);
        Assert.Equal(new Exception[] { primary, cleanup }, compound.InnerExceptions);
        AssertPrivate(failure);
        Assert.NotNull(temporary);
        Assert.Equal(!cleanupSync, File.Exists(temporary));
        Assert.False(File.Exists(fixture.FilePath));
    }

    [Fact]
    public async Task ColdNestedBootstrapAndFreshOwnerRetryConfirmAllAncestorsWithoutReadCreation()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Linux directory persistence boundary.");
        using var fixture = new DirectoryFixture();
        var root = Path.Combine(fixture.Root, "cold", "nested", "settings");
        var visited = new List<(string Path, bool NoFollow)>();
        var failFirst = true;
        var publishes = 0;
        Action<string, bool> sync = (path, noFollow) =>
        {
            visited.Add((path, noFollow));
            if (failFirst) { failFirst = false; throw new IOException("Injected bootstrap failure."); }
            LinuxDirectoryDurability.Synchronize(path, "Web Search fixture directory", noFollow);
        };
        Action<string, string> publish = (source, target) =>
        {
            Assert.Contains((root, true), visited);
            for (var parent = Path.GetDirectoryName(root); parent is not null; parent = Path.GetDirectoryName(parent))
                Assert.Contains((parent, false), visited);
            File.Move(source, target, overwrite: true);
            publishes++;
        };
        var first = new WebSearchSettingsStore(root, sync, publish, File.Delete);
        Assert.Equal(Guid.Empty, (await first.ReadAsync(default)).Revision);
        Assert.False(Directory.Exists(root));
        await Assert.ThrowsAsync<WebSearchException>(() => first.UpdateAsync(Replace(), default));
        Assert.True(Directory.Exists(root));
        Assert.Empty(Directory.EnumerateFiles(root));
        visited.Clear();
        var restarted = new WebSearchSettingsStore(root, sync, publish, File.Delete);
        await restarted.UpdateAsync(Replace(), default);
        Assert.Equal(1, publishes);
        Assert.Equal(FixtureKey, (await restarted.ReadAsync(default)).Key);
    }

    [Fact]
    public async Task RootLinksRejectWhileTrustedConfiguredAncestorLinksRemainSupported()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Linux directory persistence boundary.");
        using var fixture = new DirectoryFixture();
        Directory.CreateDirectory(fixture.Root);
        var target = Directory.CreateDirectory(Path.Combine(fixture.Root, "target")).FullName;
        var link = Path.Combine(fixture.Root, "linked-parent");
        Directory.CreateSymbolicLink(link, target);
        var strict = new WebSearchSettingsStore(link + Path.DirectorySeparatorChar);
        Assert.Equal("configuration_unavailable", (await Assert.ThrowsAsync<WebSearchException>(() =>
            strict.UpdateAsync(Replace(), default))).Code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        var trusted = new WebSearchSettingsStore(Path.Combine(link, "private-settings"));
        var saved = await trusted.UpdateAsync(Replace(), default);
        Assert.Equal(saved.Revision, (await trusted.ReadAsync(default)).Revision);
    }

    // Settings an earlier version kept per account are adopted once, when the server starts, never by a read.
    [Fact]
    public async Task EarlierPerAccountSettingsAreAdoptedOnceAtStartAndNeverByARead()
    {
        using var fixture = new DirectoryFixture();
        Directory.CreateDirectory(fixture.Root);
        var revision = Guid.NewGuid();
        string Legacy(Guid revisionId) => JsonSerializer.Serialize(new
        { version = 1, revision = revisionId, enabled = true, safeSearch = "strict", country = "US", language = "en", apiKey = FixtureKey });
        var single = Path.Combine(fixture.Root, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(single, Legacy(revision));
        var started = new WebSearchSettingsStore(fixture.Root);
        Assert.Null(started.AdoptLegacyState());
        Assert.False(File.Exists(single));
        var adopted = await started.ReadAsync(default);
        Assert.Equal(revision, adopted.Revision);
        Assert.Equal("strict", adopted.Preferences.SafeSearch);

        // Once the server is running, a read is a read: what appears beside the instance's file later is never adopted.
        using var fresh = new DirectoryFixture();
        Directory.CreateDirectory(fresh.Root);
        var running = new WebSearchSettingsStore(fresh.Root);
        Assert.Null(running.AdoptLegacyState());
        var late = Path.Combine(fresh.Root, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(late, Legacy(Guid.NewGuid()));
        Assert.Equal(Guid.Empty, (await running.ReadAsync(default)).Revision);
        Assert.True(File.Exists(late));
        Assert.False(File.Exists(fresh.FilePath));
    }

    // More than one account's settings is an operator's decision: nothing moves, and Web Search says so rather than reading as
    // unconfigured, until a restart after the decision.
    [Fact]
    public async Task SettingsFromSeveralAccountsWaitForTheOperatorAndAreReportedNotShadowed()
    {
        using var fixture = new DirectoryFixture();
        Directory.CreateDirectory(fixture.Root);
        var first = Path.Combine(fixture.Root, Guid.NewGuid().ToString("N") + ".json");
        var second = Path.Combine(fixture.Root, Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(first, "{}");
        await File.WriteAllTextAsync(second, "{}");
        var store = new WebSearchSettingsStore(fixture.Root);
        // The operator learns why from the log the server writes with what this returns.
        Assert.Contains("2 legacy per-account settings files", Assert.IsType<WebSearchException>(store.AdoptLegacyState()).Message, StringComparison.Ordinal);
        var refused = await Assert.ThrowsAsync<WebSearchException>(() => store.ReadAsync(default));
        Assert.Equal("configuration_unavailable", refused.Code);
        Assert.Contains("more than one account", refused.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(first) && File.Exists(second));
        Assert.False(File.Exists(fixture.FilePath));

        File.Delete(second);
        var restarted = new WebSearchSettingsStore(fixture.Root);
        Assert.Null(restarted.AdoptLegacyState());
        Assert.True(File.Exists(fixture.FilePath));
    }

    private static WebSearchSettingsUpdate Replace() => new(Guid.Empty, true, "moderate", "US", "en", "replace", FixtureKey);
    private static void AssertPrivate(WebSearchException failure)
    {
        Assert.Equal("configuration_unavailable", failure.Code);
        foreach (var text in new[] { failure.Message, failure.ToString(), failure.ToolResult(),
                     JsonSerializer.Serialize(new { error = failure.Message, code = failure.Code, retryAt = failure.RetryAt }) })
        {
            Assert.DoesNotContain(FixtureKey, text, StringComparison.Ordinal);
            Assert.DoesNotContain(FixtureQuery, text, StringComparison.Ordinal);
        }
    }

    private sealed class DirectoryFixture : IDisposable
    {
        private readonly string container = Directory.CreateTempSubdirectory("harness-web-search-persistence-").FullName;
        internal string Root => Path.Combine(container, "settings");
        internal string FilePath => Path.Combine(Root, "instance.json");
        internal WebSearchSettingsStore Store(Action<string, bool> sync,
            Action<string, string> publish, Action<string>? remove = null) => new(Root, sync, publish, remove ?? File.Delete);
        public void Dispose() => Directory.Delete(container, recursive: true);
    }
}
