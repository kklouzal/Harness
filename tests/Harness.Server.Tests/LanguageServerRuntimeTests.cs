using System.Text.Json.Nodes;
using Xunit;

namespace Harness.Server.Tests;

// Real processes: the deterministic fake language server under the managed Landlock sandbox
// (the production sidecar uses the trusted launcher, checked by scripts/test-language-runtime.mjs).
public sealed class LanguageServerRuntimeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    [Fact]
    public async Task StartsLazilyReportsPushDiagnosticsAndTheirBaseline()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest());
        Assert.Empty(fixture.Manager.Status());
        fixture.Write("src/a.fake", "ok\nERROR: bad thing\n");
        var token = TestContext.Current.CancellationToken;

        var first = await fixture.Manager.SyncAsync(fixture.Root, pack, "src/a.fake", null, "ok\n", Wait, token);
        Assert.Equal(LanguageStatus.Ok, first.Status);
        Assert.True(first.Complete);
        Assert.True(first.BaselineComplete);
        Assert.Empty(first.Baseline!);
        var problem = Assert.Single(first.Current);
        Assert.Equal(("error", 2, 8, "bad thing", "fake", "E1"), (problem.Severity, problem.Line, problem.Column, problem.Message, problem.Source, problem.Code));
        var session = Assert.Single(fixture.Manager.Status());
        Assert.Equal("ready", session.State);
        Assert.Equal(1, session.OpenDocuments);

        // The open document's analysis is the next baseline.
        var second = await fixture.Manager.SyncAsync(fixture.Root, pack, "src/a.fake", "ok\nWARN: minor\n", "ok\nERROR: bad thing\n", Wait, token);
        Assert.Equal("bad thing", Assert.Single(second.Baseline!).Message);
        Assert.Equal("warning", Assert.Single(second.Current).Severity);
    }

    [Theory]
    [InlineData("--pull")]
    [InlineData("--no-version")]
    [InlineData("--utf32")]
    public async Task PullUnversionedAndUtf32ServersConvergeOnTheSameDiagnostics(string flag)
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(serverArgs: [flag]));
        var token = TestContext.Current.CancellationToken;
        var result = await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "é😀 ERROR: wide\n", null, Wait, token);
        Assert.True(result.Complete);
        var problem = Assert.Single(result.Current);
        // Columns count Unicode scalars whatever the negotiated encoding.
        Assert.Equal((1, 11, "wide"), (problem.Line, problem.Column, problem.Message));
    }

    [Fact]
    public async Task ManifestSettingsAnswerConfigurationRequests()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(settings: new JsonObject { ["fake"] = new JsonObject { ["loud"] = true } }));
        var result = await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, TestContext.Current.CancellationToken);
        Assert.Equal("loud setting active", Assert.Single(result.Current).Message);
    }

    [Fact]
    public async Task ASilentServerTimesOutWithinTheWaitAndReportsIncompleteResults()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(serverArgs: ["--never-publish"]));
        var token = TestContext.Current.CancellationToken;
        // Warm until the server is ready, however slow its start under load: a server still starting at the end of
        // the timed wait answers starting (docs/language-packs.md), which is not what this test is about. A ready
        // server that never publishes answers timeout.
        var warm = await fixture.Manager.SyncAsync(fixture.Root, pack, "warm.fake", "x\n", null, TimeSpan.FromMilliseconds(500), token);
        for (var attempt = 0; warm.Status == LanguageStatus.Starting && attempt < 60; attempt++)
            warm = await fixture.Manager.SyncAsync(fixture.Root, pack, "warm.fake", "x\n", null, TimeSpan.FromMilliseconds(500), token);
        Assert.Equal(LanguageStatus.Timeout, warm.Status);
        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "ERROR: x\n", null, TimeSpan.FromMilliseconds(700), token);
        Assert.Equal(LanguageStatus.Timeout, result.Status);
        Assert.False(result.Complete);
        Assert.InRange(started.Elapsed, TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ASlowStartReportsStartingThenServesOnceReady()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(serverArgs: ["--slow-init=1500"]));
        var token = TestContext.Current.CancellationToken;
        var early = await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "ERROR: x\n", null, TimeSpan.FromMilliseconds(200), token);
        Assert.Equal(LanguageStatus.Starting, early.Status);
        Assert.Contains("still starting", early.Message);
        var later = await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "ERROR: x\n", null, Wait, token);
        Assert.Equal(LanguageStatus.Ok, later.Status);
        Assert.Single(later.Current);
    }

    [Fact]
    public async Task CrashesRestartWithBackoffAndRepeatedCrashesDisableTheSession()
    {
        var clock = new ManualLanguageClock(DateTimeOffset.UtcNow);
        await using var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions { MaximumCrashes = 3 }, clock);
        var marker = Path.Combine(fixture.Directory.FullName, "starts.log");
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(serverArgs: ["--crash-on-open", $"--marker={marker}"]));
        var token = TestContext.Current.CancellationToken;

        async Task<LanguageSyncResult> AttemptAsync() =>
            await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, TimeSpan.FromSeconds(3), token);

        await AttemptAsync();
        await WaitForStateAsync(fixture, "restarting");
        var backoff = await AttemptAsync();
        Assert.Equal(LanguageStatus.Starting, backoff.Status);
        Assert.Contains("restarts in", backoff.Message);
        Assert.Single(File.ReadAllLines(marker)); // No restart before the backoff elapsed.

        clock.Advance(TimeSpan.FromSeconds(1.5));
        await AttemptAsync();
        await WaitForStateAsync(fixture, "restarting");
        Assert.Equal(2, File.ReadAllLines(marker).Length);
        clock.Advance(TimeSpan.FromSeconds(3));
        await AttemptAsync();
        await WaitForStateAsync(fixture, "failed");
        var disabled = await AttemptAsync();
        Assert.Contains("disabled after repeated failures", disabled.Message);
        Assert.Equal(3, File.ReadAllLines(marker).Length);
        Assert.Equal(2, Assert.Single(fixture.Manager.Status()).Restarts);
    }

    [Theory]
    [InlineData("--oversized")]
    [InlineData("--malformed-header")]
    [InlineData("--bad-json")]
    public async Task ProtocolViolationsEndTheServerAndAreReportedNotHung(string flag)
    {
        await using var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions { MaximumMessageBytes = 1 << 20 });
        var marker = Path.Combine(fixture.Directory.FullName, "starts");
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(serverArgs: [flag, "--marker=" + marker]));
        var token = TestContext.Current.CancellationToken;
        var started = System.Diagnostics.Stopwatch.StartNew();
        LanguageSyncResult? result = null;
        try { result = await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, TimeSpan.FromSeconds(5), token); }
        catch (IOException) { /* The endpoint maps this to status unavailable. */ }
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(8));
        Assert.True(result is null || !result.Complete);
        var state = await WaitForStateAsync(fixture, "restarting");
        Assert.Contains("protocol failure: Language server ", state.Error); // Not how the stop below ended the process.
        // The violating server would otherwise keep running unread (it exits only on stdin EOF).
        var pid = int.Parse(Assert.Single(File.ReadAllLines(marker)).Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (ProcessRuns(pid) && DateTime.UtcNow < deadline) await Task.Delay(50, token);
        Assert.False(ProcessRuns(pid), $"language server process {pid} was not stopped after its protocol violation");
    }

    private static bool ProcessRuns(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    [Fact]
    public async Task ALinterThatExitsCrashesTheWholeSessionForARestart()
    {
        var linters = new JsonArray(new JsonObject
        {
            ["id"] = "fake-lint",
            ["command"] = "${tool:node}",
            ["args"] = new JsonArray("${component:server}/fake-lsp-server.mjs", "--exit-after=200"),
            ["memory_limit_mib"] = 128,
            ["startup_timeout_seconds"] = 20
        });
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(linters: linters));
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, TestContext.Current.CancellationToken);
        var state = await WaitForStateAsync(fixture, "restarting");
        Assert.Contains("fake-lint exited", state.Error);
    }

    [Theory]
    [InlineData("--null-version")]
    [InlineData("--reencode-uris")]
    public async Task NullVersionsAndOtherUriSpellingsStillMatchTheDocument(string flag)
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(serverArgs: [flag]));
        var token = TestContext.Current.CancellationToken;
        var result = await fixture.Manager.SyncAsync(fixture.Root, pack, "dir+x/a b@c.fake", "ERROR: spelled\n", null, Wait, token);
        Assert.True(result.Complete);
        Assert.Equal("spelled", Assert.Single(result.Current).Message);
        Assert.Equal("ready", Assert.Single(fixture.Manager.Status()).State);
        var listed = await fixture.Manager.DiagnosticsAsync(fixture.Root, pack, null, true, Wait, token);
        Assert.Equal("dir+x/a b@c.fake", Assert.Single(listed.Files).Path);
    }

    [Fact]
    public async Task InitializeNamesNoParentProcessForServersToWatch()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(serverArgs: ["--watch-parent"]));
        var result = await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "ERROR: x\n", null, Wait, TestContext.Current.CancellationToken);
        Assert.Equal(LanguageStatus.Ok, result.Status);
        Assert.Equal("ready", Assert.Single(fixture.Manager.Status()).State);
    }

    [Fact]
    public async Task ListingAnalysedFilesNeverStartsAServer()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest());
        var listed = await fixture.Manager.DiagnosticsAsync(fixture.Root, pack, null, true, Wait, TestContext.Current.CancellationToken);
        Assert.Empty(listed.Files);
        Assert.Empty(fixture.Manager.Status());
    }

    [Fact]
    public async Task IdleSessionsStopAndRemovedPacksStopAtHousekeeping()
    {
        var clock = new ManualLanguageClock(DateTimeOffset.UtcNow);
        await using var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions { IdleTimeout = TimeSpan.FromMinutes(1) }, clock);
        var pack = fixture.Publish(LanguagePackTestKit.Manifest());
        var token = TestContext.Current.CancellationToken;
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, token);
        await fixture.Manager.HousekeepAsync();
        Assert.Single(fixture.Manager.Status());
        clock.Advance(TimeSpan.FromMinutes(2));
        await fixture.Manager.HousekeepAsync();
        Assert.Empty(fixture.Manager.Status());

        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, token);
        new LanguagePackFiles(fixture.ToolsRoot).ReplaceIndex([]);
        await fixture.Manager.HousekeepAsync();
        Assert.Empty(fixture.Manager.Status());
        var failure = Assert.Throws<LanguageOperationException>(() => fixture.Manager.ResolvePack(pack.Id, pack.Version));
        Assert.Equal(LanguageStatus.Unavailable, failure.Status);
    }

    [Fact]
    public async Task APacksIdleGraceOverridesTheDefaultAndListingKeepsTheSessionWarm()
    {
        var clock = new ManualLanguageClock(DateTimeOffset.UtcNow);
        await using var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions { IdleTimeout = TimeSpan.FromMinutes(1) }, clock);
        var manifest = LanguagePackTestKit.Manifest();
        manifest["language_server"]!["idle_timeout_minutes"] = 90;
        var pack = fixture.Publish(manifest);
        Assert.Equal(TimeSpan.FromMinutes(90), fixture.Manager.IdleGrace(pack));
        Assert.Equal(TimeSpan.FromMinutes(60), new LanguageRuntimeOptions().IdleTimeout);
        var token = TestContext.Current.CancellationToken;
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, token);
        clock.Advance(TimeSpan.FromMinutes(80));
        await fixture.Manager.HousekeepAsync();
        Assert.Single(fixture.Manager.Status());
        // Listing what the server analysed is a use: it restarts the grace without starting anything.
        await fixture.Manager.DiagnosticsAsync(fixture.Root, pack, null, true, Wait, token);
        clock.Advance(TimeSpan.FromMinutes(80));
        await fixture.Manager.HousekeepAsync();
        Assert.Single(fixture.Manager.Status());
        clock.Advance(TimeSpan.FromMinutes(11));
        await fixture.Manager.HousekeepAsync();
        Assert.Empty(fixture.Manager.Status());
    }

    [Fact]
    public async Task CgroupMemoryPressureStopsIdleWarmSessionsFirst()
    {
        var cgroup = Directory.CreateTempSubdirectory("harness-cgroup-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(cgroup, "memory.max"), "1000\n");
            File.WriteAllText(Path.Combine(cgroup, "memory.current"), "500\n");
            await using var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions { CgroupDirectory = cgroup });
            var pack = fixture.Publish(LanguagePackTestKit.Manifest());
            var token = TestContext.Current.CancellationToken;
            await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, token);
            var other = new LanguageRoot("agent:other", fixture.Workspaces.EnsureAgentWorkspace(Guid.NewGuid()));
            await fixture.Manager.SyncAsync(other, pack, "b.fake", "x\n", null, Wait, token);
            Assert.Equal(0.5, ContainerMemory.Read(cgroup)!.Value.WorkingSetRatio);
            await fixture.Manager.HousekeepAsync();
            Assert.Equal(2, fixture.Manager.Status().Count);

            // Usage above the threshold that is mostly reclaimable page cache (npm install, cargo build and git
            // leave plenty) is no pressure: the working set is usage less inactive_file, as the kubelet counts it.
            File.WriteAllText(Path.Combine(cgroup, "memory.current"), "950\n");
            File.WriteAllText(Path.Combine(cgroup, "memory.stat"), "anon 300\nfile 650\nactive_file 100\ninactive_file 550\n");
            Assert.Equal(0.4, ContainerMemory.Read(cgroup)!.Value.WorkingSetRatio);
            Assert.Equal(700, ContainerMemory.Read(cgroup)!.Value.Available);
            await fixture.Manager.HousekeepAsync();
            Assert.Equal(2, fixture.Manager.Status().Count);

            // 82 % of the limit: one 0.05 step above the 80 % threshold stops the least recently used idle session.
            File.WriteAllText(Path.Combine(cgroup, "memory.stat"), "anon 800\nfile 145\nshmem 5\nactive_file 10\ninactive_file 130\n");
            File.WriteAllText(Path.Combine(cgroup, "memory.current"), "950\n");
            Assert.Equal(0.82, ContainerMemory.Read(cgroup)!.Value.WorkingSetRatio, 6);
            Assert.Equal(190, ContainerMemory.Read(cgroup)!.Value.Available); // Files in tmpfs cannot be given back.
            await fixture.Manager.HousekeepAsync();
            Assert.Equal("agent:other", Assert.Single(fixture.Manager.Status()).RootKey);
            File.WriteAllText(Path.Combine(cgroup, "memory.max"), "max\n");
            Assert.Null(ContainerMemory.Read(cgroup));
        }
        finally
        {
            Directory.Delete(cgroup, recursive: true);
        }
    }

    [Fact]
    public async Task HousekeepingRunsOnlyWhileSessionsExist()
    {
        var clock = new ManualLanguageClock(DateTimeOffset.UtcNow);
        await using var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions
        {
            IdleTimeout = TimeSpan.FromMinutes(1),
            HousekeepingInterval = TimeSpan.FromMilliseconds(50)
        }, clock);
        var pack = fixture.Publish(LanguagePackTestKit.Manifest());
        var token = TestContext.Current.CancellationToken;
        Assert.False(fixture.Manager.HousekeepingActive); // An unused runtime has no timer.
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, token);
        Assert.True(fixture.Manager.HousekeepingActive);
        await Task.Delay(200, token);
        Assert.Single(fixture.Manager.Status()); // Warm within its grace.
        clock.Advance(TimeSpan.FromMinutes(2));
        // The pass that stops the last (idle) session also ends the loop.
        for (var attempt = 0; attempt < 200 && (fixture.Manager.HousekeepingActive || fixture.Manager.Status().Count > 0); attempt++)
            await Task.Delay(50, token);
        Assert.Empty(fixture.Manager.Status());
        Assert.False(fixture.Manager.HousekeepingActive);
        // The next admission starts it again.
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, token);
        Assert.True(fixture.Manager.HousekeepingActive);
    }

    [Fact]
    public async Task LintersWithMarkerFilesStartOnlyInRootsThatHaveThem()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var marker = Path.Combine(fixture.Directory.FullName, "linter-starts");
        var linters = new JsonArray(new JsonObject
        {
            ["id"] = "fake-lint",
            ["command"] = "${tool:node}",
            ["args"] = new JsonArray("${component:server}/fake-lsp-server.mjs", "--marker=" + marker),
            ["memory_limit_mib"] = 128,
            ["startup_timeout_seconds"] = 20,
            ["when_files"] = new JsonArray("lint.config.*"),
            ["settings"] = new JsonObject { ["fake"] = new JsonObject() } // Parsed anew per request; identity is the linter id.
        });
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(linters: linters));
        var token = TestContext.Current.CancellationToken;
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, token);
        Assert.False(File.Exists(marker));
        Assert.Null(Assert.Single(fixture.Manager.Status()).Error);

        var configured = new LanguageRoot("agent:configured", fixture.Workspaces.EnsureAgentWorkspace(Guid.NewGuid()));
        File.WriteAllText(Path.Combine(configured.Directory, "lint.config.json"), "{}");
        await fixture.Manager.SyncAsync(configured, pack, "a.fake", "x\n", null, Wait, token);
        Assert.Single(File.ReadAllLines(marker));

        // A configuration created in a root whose session already runs restarts it with the linter.
        File.WriteAllText(Path.Combine(fixture.Root.Directory, "lint.config.yaml"), "");
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, token);
        Assert.Equal(2, File.ReadAllLines(marker).Length);
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "y\n", null, Wait, token);
        Assert.Equal(2, File.ReadAllLines(marker).Length); // Unchanged markers keep the session.
    }

    [Fact]
    public async Task ServersAboveTheirMemoryLimitAreStopped()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(serverArgs: ["--allocate=160"], memoryLimit: 100));
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, TestContext.Current.CancellationToken);
        await fixture.Manager.HousekeepAsync();
        var session = Assert.Single(fixture.Manager.Status());
        Assert.Equal("restarting", session.State);
        Assert.Contains("above its 100 MiB limit", session.Error);
    }

    [Fact]
    public async Task SessionCapacityEvictsTheLeastRecentlyUsedIdleSession()
    {
        await using var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions { MaximumSessions = 1 });
        var pack = fixture.Publish(LanguagePackTestKit.Manifest());
        var token = TestContext.Current.CancellationToken;
        await fixture.Manager.SyncAsync(fixture.Root, pack, "a.fake", "x\n", null, Wait, token);
        var other = new LanguageRoot("agent:other", fixture.Workspaces.EnsureAgentWorkspace(Guid.NewGuid()));
        var result = await fixture.Manager.SyncAsync(other, pack, "b.fake", "ERROR: y\n", null, Wait, token);
        Assert.Single(result.Current);
        Assert.Equal("agent:other", Assert.Single(fixture.Manager.Status()).RootKey);
    }

    [Fact]
    public async Task NavigationClosesTheLeastRecentlyUsedDocumentsToo()
    {
        await using var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions { MaximumOpenDocuments = 2 });
        var pack = fixture.Publish(LanguagePackTestKit.Manifest());
        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            fixture.Write(name + ".fake", "def alpha\n");
            await fixture.Manager.NavigateAsync(fixture.Root, pack, new LanguageNavigation("hover", name + ".fake", 1, 5, null, null),
                TestContext.Current.CancellationToken);
        }
        Assert.Equal(2, Assert.Single(fixture.Manager.Status()).OpenDocuments);
    }

    [Fact]
    public async Task ALatePublicationOfAClosedDocumentDoesNotAnswerForItsNextText()
    {
        await using var fixture = new LanguageRuntimeFixture(new LanguageRuntimeOptions { MaximumOpenDocuments = 1 });
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(serverArgs: ["--publish-on-close"]));
        async Task<LanguageSyncResult> Sync(string path, string text) =>
            await fixture.Manager.SyncAsync(fixture.Root, pack, path, text, null, Wait, TestContext.Current.CancellationToken);
        await Sync("a.fake", "one\n");
        Assert.Single((await Sync("a.fake", "ERROR: two\n")).Current); // Version 2.
        await Sync("b.fake", "x\n"); // Closes a.fake, whose version 2 the server then publishes once more.
        await Sync("b.fake", "y\n"); // Answered after that publication.
        var reopened = await Sync("a.fake", "three\n"); // Version 1 again.
        Assert.True(reopened.Complete);
        Assert.Empty(reopened.Current);
    }

    [Fact]
    public async Task NavigationReturnsBoundedRootRelativeResultsAndARenamePreviewWithoutWriting()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest());
        var source = "def alpha\ncall alpha\n";
        fixture.Write("m.fake", source);
        var token = TestContext.Current.CancellationToken;
        async Task<JsonObject> Run(string action, int line, int column, string? name = null, string? query = null) =>
            await fixture.Manager.NavigateAsync(fixture.Root, pack, new LanguageNavigation(action, "m.fake", line, column, name, query), token);

        var definition = await Run("definition", 2, 7);
        var location = Assert.Single(definition["locations"]!.AsArray())!;
        Assert.Equal(("m.fake", 1, 5, "def alpha"), (location["path"]!.GetValue<string>(), location["line"]!.GetValue<int>(),
            location["column"]!.GetValue<int>(), location["text"]!.GetValue<string>()));
        Assert.Equal(2, (await Run("references", 1, 6))["locations"]!.AsArray().Count);
        Assert.Equal("hover: alpha", (await Run("hover", 1, 6))["contents"]!.GetValue<string>());
        var symbol = Assert.Single((await Run("symbols", 1, 1))["symbols"]!.AsArray())!;
        Assert.Equal(("alpha", "function"), (symbol["name"]!.GetValue<string>(), symbol["kind"]!.GetValue<string>()));
        Assert.Single((await Run("symbols", 1, 1, query: "alpha"))["symbols"]!.AsArray());

        var rename = await Run("rename_preview", 1, 6, "beta");
        Assert.False(rename["applied"]!.GetValue<bool>());
        Assert.Contains("file_edit", rename["note"]!.GetValue<string>());
        var file = Assert.Single(rename["files"]!.AsArray())!;
        Assert.Equal(2, file["edits"]!.GetValue<int>());
        Assert.Contains("+def beta", file["diff"]!.GetValue<string>());
        Assert.Equal(source, File.ReadAllText(Path.Combine(fixture.Workspace, "m.fake")));
    }

    [Fact]
    public async Task DirectoryDiagnosticsListAnalysedFilesOnly()
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest());
        var token = TestContext.Current.CancellationToken;
        fixture.Write("src/a.fake", "ERROR: one\n");
        fixture.Write("src/b.fake", "ERROR: never opened\n");
        var file = await fixture.Manager.DiagnosticsAsync(fixture.Root, pack, "src/a.fake", false, Wait, token);
        Assert.Equal("one", Assert.Single(Assert.Single(file.Files).Diagnostics).Message);
        var directory = await fixture.Manager.DiagnosticsAsync(fixture.Root, pack, "src", true, Wait, token);
        Assert.Equal("src/a.fake", Assert.Single(directory.Files).Path);
    }

    [Theory]
    [InlineData("stdin", "", LanguageStatus.Ok)]
    [InlineData("stdin", "--fail", LanguageStatus.Failed)]
    [InlineData("stdin", "--sleep", LanguageStatus.Timeout)]
    [InlineData("in_place", "", LanguageStatus.Ok)]
    public async Task FormattersRunConfinedAndReportFailuresAndTimeouts(string mode, string flag, string expected)
    {
        await using var fixture = new LanguageRuntimeFixture();
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(formatter: flag.Length == 0
            ? LanguagePackTestKit.Formatter(mode) : LanguagePackTestKit.Formatter(mode, flag)));
        fixture.Write("a.fake", "x  \ny\t\n");
        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await fixture.Manager.FormatAsync(fixture.Root, pack, "a.fake", mode == "stdin" ? "x  \ny\t\n" : null,
            TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Status);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(12));
        if (expected == LanguageStatus.Failed) Assert.Contains("syntax error at 1:1", result.Message);
        if (expected == LanguageStatus.Ok && mode == "stdin") Assert.Equal("x\ny\n", result.Content);
        if (mode == "in_place") Assert.Equal("x\ny\n", File.ReadAllText(Path.Combine(fixture.Workspace, "a.fake")));
    }

    [Fact]
    public async Task LanguageServersCannotWriteOutsideTheirRoot()
    {
        await using var fixture = new LanguageRuntimeFixture();
        // /tmp is a shared writable volatile tree inside the sandbox too; the test output
        // directory is outside every grant except read/execute.
        var escape = Path.Combine(AppContext.BaseDirectory, $"escape-{Guid.NewGuid():N}.txt");
        var pack = fixture.Publish(LanguagePackTestKit.Manifest(formatter: new JsonObject
        {
            ["id"] = "writer",
            ["command"] = "${tool:node}",
            ["args"] = new JsonArray("-e", $"require('fs').writeFileSync('{escape}','x')"),
            ["mode"] = "stdin",
            ["timeout_seconds"] = 5
        }));
        var result = await fixture.Manager.FormatAsync(fixture.Root, pack, "a.fake", "x", TestContext.Current.CancellationToken);
        Assert.Equal(LanguageStatus.Failed, result.Status);
        Assert.False(File.Exists(escape));
    }

    private static async Task<LanguageSessionStatus> WaitForStateAsync(LanguageRuntimeFixture fixture, string state)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (fixture.Manager.Status().SingleOrDefault() is { } status && status.State == state) return status;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        throw new Xunit.Sdk.XunitException($"Session did not reach {state}: {fixture.Manager.Status().SingleOrDefault()}");
    }
}
