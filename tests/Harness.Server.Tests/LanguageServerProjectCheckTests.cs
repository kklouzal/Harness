// The project-check sandbox is Linux-only; Unix modes are part of what these tests check.
#pragma warning disable CA1416
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Harness.Server.Tests;

// Project checks under the managed Landlock sandbox: a real worktree layout outside /tmp (whose
// fixed writable rule would mask the read-only policy), fixture packs around fake-check.mjs.
public sealed class LanguageServerProjectCheckTests : IAsyncDisposable
{
    private readonly ProjectLayoutFixture _layout;
    private readonly LanguageRuntimeFixture _runtime;

    public LanguageServerProjectCheckTests()
    {
        var parent = ProjectLayoutFixture.ConfinementParent();
        Assert.SkipWhen(parent is null, "The test output lies under /tmp, whose writable sandbox rule would mask the read-only worktree.");
        _layout = new ProjectLayoutFixture(parent);
        _layout.CreateGitLayout();
        _runtime = new LanguageRuntimeFixture();
    }

    public async ValueTask DisposeAsync()
    {
        await _runtime.DisposeAsync();
        _layout.Dispose();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static JsonObject Check(string id, string scope, string[] args, int timeout = 30, string[]? fileArgs = null,
        string[]? whenFiles = null, string[]? requiresPaths = null, string[]? files = null)
    {
        var check = new JsonObject
        {
            ["id"] = id,
            ["name"] = "fake " + id,
            ["command"] = "${tool:node}",
            ["args"] = new JsonArray(new[] { "${component:server}/fake-check.mjs" }.Concat(args).Select(value => (JsonNode)value!).ToArray()),
            ["output"] = "gcc",
            ["timeout_seconds"] = timeout,
            ["scope"] = scope
        };
        if (fileArgs is not null)
            check["file_args"] = new JsonArray(new[] { "${component:server}/fake-check.mjs" }.Concat(fileArgs).Select(value => (JsonNode)value!).ToArray());
        if (whenFiles is not null) check["when_files"] = new JsonArray(whenFiles.Select(value => (JsonNode)value!).ToArray());
        if (requiresPaths is not null) check["requires_paths"] = new JsonArray(requiresPaths.Select(value => (JsonNode)value!).ToArray());
        if (files is not null) check["files"] = new JsonArray(files.Select(value => (JsonNode)value!).ToArray());
        return check;
    }

    private InstalledLanguagePack Publish(string id, params JsonObject[] checks)
    {
        var manifest = LanguagePackTestKit.Manifest(id);
        manifest["project_checks"] = new JsonArray(checks.Select(check => (JsonNode)check).ToArray());
        manifest["default_ignores"] = new JsonArray("generated/");
        return _runtime.Publish(manifest);
    }

    private ProjectCheckRoot Root(CodingMode mode = CodingMode.Build) =>
        LanguageServerEndpoints.ResolveProjectCheckRoot(_layout.Workspaces, _layout.Descriptor(mode));

    private void Write(string path, string text = "x\n")
    {
        var full = Path.Combine(_layout.Worktree, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private async Task<ProjectCheckResult> RunOneAsync(string pack, IReadOnlyCollection<string>? changed = null,
        LanguageProjectCheckRunner? runner = null, CodingMode mode = CodingMode.Build, int seconds = 60)
    {
        runner ??= new LanguageProjectCheckRunner(_runtime.Manager);
        var reply = await runner.RunAsync(Root(mode), [pack], changed, TimeSpan.FromSeconds(seconds), Token);
        return Assert.Single(reply.Packs);
    }

    [Fact]
    public async Task AFullFilesRunChecksEveryMatchingFileOutsideIgnoredAndHiddenDirectories()
    {
        Publish("fake", Check("lint", "files", ["files", "${files}"]));
        Write("a.fake");
        Write("src/b.fake");
        Write("src/notes.txt");
        Write("node_modules/dep/c.fake");
        Write(".hidden/d.fake");
        Write("generated/e.fake");
        var result = await RunOneAsync("fake");
        Assert.Equal(("ok", "files", 2), (result.Status, result.Scope, result.AnalyzedFiles));
        Assert.Null(result.ScopedPaths);
        Assert.Equal(["a.fake", "src/b.fake"], result.Items.Select(item => item.Path));
        var item = result.Items[0];
        Assert.Equal(("warning", "lint", "fake-file", 1, 1), (item.Severity, item.Source, item.Code, item.Line, item.Column));
        var scratch = Path.Combine(_layout.Project, "caches", "project-checks", _layout.ConversationId.ToString("D"), "fake.lint");
        Assert.Contains($"HOME {Path.Combine(scratch, "home")}", item.Message);
        Assert.Equal(new ProjectCheckTotals(0, 2, 0, 0), result.Totals);
        Assert.True(result.DurationMs > 0);
    }

    [Theory]
    [InlineData("build")]
    [InlineData("plan")]
    public async Task ChecksCannotWriteIntoTheWorktreeButKeepTheirScratchBetweenRuns(string modeName)
    {
        var mode = modeName == "plan" ? CodingMode.Plan : CodingMode.Build;
        Publish("fake", Check("probe", "project", ["probe"]));
        var first = await RunOneAsync("fake", mode: mode);
        Assert.Equal("ok", first.Status);
        Assert.False(File.Exists(Path.Combine(_layout.Worktree, "written-by-check")));
        Assert.Contains(first.Items, item => item.Code == "worktree-refused");
        Assert.DoesNotContain(first.Items, item => item.Code == "worktree-write");
        var scratch = Path.Combine(_layout.Project, "caches", "project-checks", _layout.ConversationId.ToString("D"), "fake.probe");
        Assert.Contains($"run 1 with TMPDIR {Path.Combine(scratch, "tmp")} proxy http://127.0.0.1:9",
            first.Items.Single(item => item.Code == "scratch-runs").Message);
        var second = await RunOneAsync("fake", mode: mode);
        Assert.Contains("run 2 ", second.Items.Single(item => item.Code == "scratch-runs").Message);
    }

    [Fact]
    public async Task ChangedPathsScopeFilesChecksAndSkipChecksTheyDoNotConcern()
    {
        Publish("fake",
            Check("lint", "files", ["files", "${files}"], whenFiles: ["fake.toml"]),
            Check("build", "project", ["files", "whole"], whenFiles: ["fake.toml"]));
        Write("fake.toml");
        Write("a.fake");
        Write("b.fake");
        var runner = new LanguageProjectCheckRunner(_runtime.Manager);
        var reply = await runner.RunAsync(Root(), ["fake"], ["a.fake", "gone.fake", "readme.md"], TimeSpan.FromSeconds(60), Token);
        var lint = reply.Packs.Single(result => result.Check == "lint");
        Assert.Equal(("ok", "files"), (lint.Status, lint.Scope));
        Assert.Equal(["a.fake", "gone.fake"], lint.ScopedPaths);
        Assert.Equal("a.fake", Assert.Single(lint.Items).Path);
        // The project check runs because a file of its pack changed.
        Assert.Equal("ok", reply.Packs.Single(result => result.Check == "build").Status);

        reply = await runner.RunAsync(Root(), ["fake"], ["readme.md"], TimeSpan.FromSeconds(60), Token);
        Assert.All(reply.Packs, result => Assert.Equal(("skipped", null), (result.Status, result.AnalyzedFiles)));

        // Only deleted files: nothing to run, and the view clears exactly those paths.
        reply = await runner.RunAsync(Root(), ["fake"], ["gone.fake"], TimeSpan.FromSeconds(60), Token);
        lint = reply.Packs.Single(result => result.Check == "lint");
        Assert.Equal(("ok", 0), (lint.Status, lint.AnalyzedFiles));
        Assert.Equal(["gone.fake"], lint.ScopedPaths);

        // A configuration marker changed: the files check re-checks everything.
        reply = await runner.RunAsync(Root(), ["fake"], ["fake.toml"], TimeSpan.FromSeconds(60), Token);
        lint = reply.Packs.Single(result => result.Check == "lint");
        Assert.Null(lint.ScopedPaths);
        Assert.Equal(2, lint.Items.Count);

        // The marker is gone: the checks do not apply any more, which is not "no changed file concerns them".
        File.Delete(Path.Combine(_layout.Worktree, "fake.toml"));
        reply = await runner.RunAsync(Root(), ["fake"], ["fake.toml"], TimeSpan.FromSeconds(60), Token);
        Assert.All(reply.Packs, result => Assert.Equal(("skipped", 0), (result.Status, result.AnalyzedFiles)));
    }

    [Fact]
    public async Task ConfigurationAndPackFilesTheCheckDoesNotTakeReCheckEveryFile()
    {
        var manifest = LanguagePackTestKit.Manifest("fake", patterns: ["*.fake", "*.fakeh"]);
        var check = Check("lint", "files", ["files", "${files}"], whenFiles: ["fake.toml"], files: ["*.fake"]);
        check["config_files"] = new JsonArray(".fakelintrc");
        manifest["project_checks"] = new JsonArray(check);
        _runtime.Publish(manifest);
        Write("fake.toml");
        Write("sub/.fakelintrc");
        Write("a.fake");
        Write("b.fake");
        Write("inc.fakeh");
        var runner = new LanguageProjectCheckRunner(_runtime.Manager);
        async Task<ProjectCheckResult> Lint(params string[] changed) =>
            Assert.Single((await runner.RunAsync(Root(), ["fake"], changed, TimeSpan.FromSeconds(60), Token)).Packs);

        // A file of the pack that the check does not take itself (a header) can change any file's findings.
        var lint = await Lint("inc.fakeh");
        Assert.Equal(("ok", null, 2), (lint.Status, lint.ScopedPaths, lint.Items.Count));
        // So can a marker that changed together with a checked file.
        lint = await Lint("fake.toml", "a.fake");
        Assert.Equal(("ok", null, 2), (lint.Status, lint.ScopedPaths, lint.Items.Count));
        // And a configuration file of the check, wherever it is.
        lint = await Lint("sub/.fakelintrc");
        Assert.Equal(("ok", null, 2), (lint.Status, lint.ScopedPaths, lint.Items.Count));
        lint = await Lint("a.fake");
        Assert.Equal(["a.fake"], lint.ScopedPaths);
        Assert.Equal("a.fake", Assert.Single(lint.Items).Path);
    }

    [Fact]
    public async Task MissingMarkersRequiredPathsToolsAndPacksAreReportedWithoutRunning()
    {
        Publish("fake",
            Check("marked", "project", ["files", "x"], whenFiles: ["fake.*.json"]),
            Check("needs", "project", ["files", "x"], requiresPaths: ["node_modules/tool/bin.js"]));
        var reply = await new LanguageProjectCheckRunner(_runtime.Manager).RunAsync(Root(), ["fake", "absent"], null,
            TimeSpan.FromSeconds(30), Token);
        Assert.Equal(("absent", "unavailable"), (reply.Packs[0].Pack, reply.Packs[0].Status));
        Assert.Equal(("marked", "skipped"), (reply.Packs[1].Check, reply.Packs[1].Status));
        Assert.Equal(("needs", "unavailable"), (reply.Packs[2].Check, reply.Packs[2].Status));
        Assert.Contains("node_modules/tool/bin.js", reply.Packs[2].Message);

        Write("fake.base.json");
        Write("node_modules/tool/bin.js");
        reply = await new LanguageProjectCheckRunner(_runtime.Manager).RunAsync(Root(), ["fake"], null, TimeSpan.FromSeconds(30), Token);
        Assert.All(reply.Packs, result => Assert.Equal("ok", result.Status));
    }

    [Fact]
    public async Task TimeoutsFailuresAndTheMemoryBoundAreCleanStatuses()
    {
        await using var runtime = new LanguageRuntimeFixture(new LanguageRuntimeOptions { MaximumProjectCheckResidentBytes = 160L << 20 });
        var manifest = LanguagePackTestKit.Manifest();
        manifest["project_checks"] = new JsonArray(Check("slow", "project", ["sleep", "30000"], timeout: 1),
            Check("broken", "project", ["fail"]));
        runtime.Publish(manifest);
        var started = DateTimeOffset.UtcNow;
        var reply = await new LanguageProjectCheckRunner(runtime.Manager).RunAsync(Root(), ["fake"], null, TimeSpan.FromSeconds(60), Token);
        Assert.Equal(("timeout", true), (reply.Packs[0].Status, reply.Packs[0].Truncated));
        Assert.Equal("early.fake", Assert.Single(reply.Packs[0].Items).Path); // Printed before the stop.
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(20));
        Assert.Equal("failed", reply.Packs[1].Status);
        Assert.Contains("exited with 3", reply.Packs[1].Message);
        Assert.Contains("fake check could not run", reply.Packs[1].Message);

        // tsc prints what stopped it on standard output.
        manifest["project_checks"] = new JsonArray(Check("misconfigured", "project", ["fail-on-stdout"]));
        runtime.Publish(manifest);
        var misconfigured = Assert.Single((await new LanguageProjectCheckRunner(runtime.Manager).RunAsync(Root(), ["fake"], null,
            TimeSpan.FromSeconds(60), Token)).Packs);
        Assert.Equal(("failed", "fake misconfigured exited with 2: error: no input files"), (misconfigured.Status, misconfigured.Message));

        manifest["project_checks"] = new JsonArray(Check("hungry", "project", ["allocate", "400"]));
        runtime.Publish(manifest);
        var hungry = Assert.Single((await new LanguageProjectCheckRunner(runtime.Manager).RunAsync(Root(), ["fake"], null,
            TimeSpan.FromSeconds(60), Token)).Packs);
        Assert.Equal("failed", hungry.Status);
        Assert.Contains("project-check memory bound", hungry.Message);
        Assert.True(hungry.PeakRssBytes > 160L << 20);
    }

    [Fact]
    public async Task TheRequestBudgetBoundsEveryCheck()
    {
        Publish("fake", Check("slow", "project", ["sleep", "30000"], timeout: 600), Check("next", "project", ["files", "x"]));
        var reply = await new LanguageProjectCheckRunner(_runtime.Manager).RunAsync(Root(), ["fake"], null, TimeSpan.FromSeconds(2), Token);
        Assert.Equal("timeout", reply.Packs[0].Status);
        Assert.Equal("timeout", reply.Packs[1].Status);
        Assert.Contains("before this check could start", reply.Packs[1].Message);
    }

    [Fact]
    public async Task ItemsAndOutputAreBoundedWhileTotalsCountEveryFinding()
    {
        await using var runtime = new LanguageRuntimeFixture(new LanguageRuntimeOptions
        {
            MaximumProjectCheckItems = 100,
            MaximumProjectCheckOutputBytes = 256 << 10
        });
        var manifest = LanguagePackTestKit.Manifest();
        manifest["project_checks"] = new JsonArray(Check("many", "project", ["many", "250"]), Check("flood", "project", ["flood", "2"]));
        runtime.Publish(manifest);
        var reply = await new LanguageProjectCheckRunner(runtime.Manager).RunAsync(Root(), ["fake"], null, TimeSpan.FromSeconds(60), Token);
        var many = reply.Packs[0];
        Assert.Equal(("ok", 100, true, 250), (many.Status, many.Items.Count, many.Truncated, many.Totals.Warning));
        var flood = reply.Packs[1];
        Assert.Equal(("ok", true), (flood.Status, flood.Truncated));
        Assert.InRange(flood.Totals.Warning, 900, 1_200); // Only complete lines of the first 256 KiB.
        Assert.Contains("was not read", flood.Message);
    }

    [Fact]
    public async Task ChecksRunOneAtATime()
    {
        Publish("fake", Check("span", "project", ["span", "700"]));
        var other = new ProjectLayoutFixture(ProjectLayoutFixture.ConfinementParent());
        try
        {
            other.CreateGitLayout();
            var runner = new LanguageProjectCheckRunner(_runtime.Manager);
            var first = runner.RunAsync(Root(), ["fake"], null, TimeSpan.FromSeconds(60), Token);
            var second = runner.RunAsync(LanguageServerEndpoints.ResolveProjectCheckRoot(other.Workspaces, other.Descriptor(CodingMode.Build)),
                ["fake"], null, TimeSpan.FromSeconds(60), Token);
            var spans = (await Task.WhenAll(first, second)).Select(reply =>
            {
                var parts = Assert.Single(Assert.Single(reply.Packs).Items).Message.Split(' ');
                return (Start: long.Parse(parts[1]), End: long.Parse(parts[2]));
            }).OrderBy(span => span.Start).ToArray();
            Assert.True(spans[1].Start >= spans[0].End, $"checks overlapped: {spans[0]} {spans[1]}");
        }
        finally
        {
            other.Dispose();
        }
    }

    [Fact]
    public async Task ScratchOfRemovedWorktreesOldAndOversizedCachesIsPruned()
    {
        Publish("fake", Check("probe", "project", ["probe"]));
        await RunOneAsync("fake");
        var parent = Path.Combine(_layout.Project, "caches", "project-checks");
        var orphan = Path.Combine(parent, Guid.NewGuid().ToString("D"), "fake.probe");
        Directory.CreateDirectory(orphan);
        var stale = Path.Combine(_layout.Project, "worktrees", Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(stale);
        var old = Path.Combine(parent, Path.GetFileName(stale), "fake.probe");
        Directory.CreateDirectory(old);
        File.WriteAllText(old + ".used", "");
        File.SetLastWriteTimeUtc(old + ".used", DateTime.UtcNow - TimeSpan.FromDays(30));
        var runner = new LanguageProjectCheckRunner(_runtime.Manager);
        runner.PruneScratch(Root());
        Assert.False(Directory.Exists(Path.GetDirectoryName(orphan)));
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(Path.Combine(parent, _layout.ConversationId.ToString("D"), "fake.probe")));

        await using var bounded = new LanguageRuntimeFixture(new LanguageRuntimeOptions { MaximumProjectCheckCacheBytes = 0 });
        var manifest = LanguagePackTestKit.Manifest();
        manifest["project_checks"] = new JsonArray(Check("probe", "project", ["probe"]));
        bounded.Publish(manifest);
        var result = Assert.Single((await new LanguageProjectCheckRunner(bounded.Manager).RunAsync(Root(), ["fake"], null,
            TimeSpan.FromSeconds(60), Token)).Packs);
        Assert.Contains("was cleared", result.Message);
        Assert.Contains("run 2 ", result.Items.Single(item => item.Code == "scratch-runs").Message);
        result = Assert.Single((await new LanguageProjectCheckRunner(bounded.Manager).RunAsync(Root(), ["fake"], null,
            TimeSpan.FromSeconds(60), Token)).Packs);
        Assert.Contains("run 1 ", result.Items.Single(item => item.Code == "scratch-runs").Message);
    }

    private string Scratch(string name) =>
        Path.Combine(_layout.Project, "caches", "project-checks", _layout.ConversationId.ToString("D"), name);

    [Fact]
    public async Task ACheckThatCannotStartFailsAloneAndTheOtherPacksResultsSurvive()
    {
        Publish("fake", Check("probe", "project", ["probe"]));
        var other = LanguagePackTestKit.Manifest("other", patterns: ["*.other"]);
        other["project_checks"] = new JsonArray(Check("lint", "files", ["files", "${files}"], files: ["*.other"]));
        _runtime.Publish(other);
        Write("a.other");
        // The check's scratch cannot be prepared (its HOME is a file), as a full or damaged volume would refuse it.
        Directory.CreateDirectory(Scratch("fake.probe"));
        File.WriteAllText(Path.Combine(Scratch("fake.probe"), "home"), "");
        var reply = await new LanguageProjectCheckRunner(_runtime.Manager).RunAsync(Root(), ["fake", "other"], null, TimeSpan.FromSeconds(60), Token);
        var failed = reply.Packs.Single(result => result.Pack == "fake");
        Assert.Equal(("probe", "failed"), (failed.Check, failed.Status));
        Assert.Contains("fake probe could not run", failed.Message);
        var lint = reply.Packs.Single(result => result.Pack == "other");
        Assert.Equal(("lint", "ok"), (lint.Check, lint.Status));
        Assert.Equal("a.other", Assert.Single(lint.Items).Path);
    }

    // clang-tidy prints each compile command's own spelling relative to the entry's directory: a
    // separate build directory's ../src/x.cpp. The check runs once per entry directory, so those
    // paths map to root-relative files; entries outside the worktree are refused and named.
    [Fact]
    public async Task ACompileDatabaseCheckMapsEntryDirectoryPathsAndRefusesForeignEntries()
    {
        var check = Check("tidy", "files", ["cdb", "${scratch}/compile-database", "${files}"], whenFiles: ["compile_commands.json"]);
        check["compile_database"] = true;
        Publish("fake", check);
        foreach (var path in new[] { "src/x.fake", "app/y.fake", "include/common.fake", "src/unlisted.fake", "generated/g.fake" }) Write(path);
        string Entry(string directory, string file, string arguments) =>
            $$"""{"directory":"{{directory}}","file":"{{file}}",{{arguments}}}""";
        Write("compile_commands.json", "[" + string.Join(",",
            Entry("build", "../src/x.fake", """ "arguments":["cc","-I../include","-c","../src/x.fake"] """),
            Entry(Path.Combine(_layout.Worktree, "app"), "y.fake", """ "command":"cc -I../include -c y.fake" """),
            Entry("/elsewhere/build", "../src/z.fake", """ "arguments":["cc","-c","../src/z.fake"] """),
            Entry("build", "../../outside.fake", """ "arguments":["cc","-c","../../outside.fake"] """),
            Entry("generated", "g.fake", """ "arguments":["cc","-c","g.fake"] """)) + "]");

        var result = await RunOneAsync("fake");
        Assert.Equal(("ok", 2, false), (result.Status, result.AnalyzedFiles, result.Truncated));
        Assert.Equal(
            [("app/y.fake", "compiled in app"), ("include/common.fake", "included"), ("src/x.fake", "compiled in build")],
            result.Items.Select(item => (item.Path, item.Message)));
        Assert.Equal("2 compile_commands.json entries lie outside the worktree and were not checked (first: directory /elsewhere/build).",
            result.Message);

        var scoped = await RunOneAsync("fake", changed: ["src/x.fake"]);
        Assert.Equal(["src/x.fake"], scoped.ScopedPaths);
        Assert.Equal(1, scoped.AnalyzedFiles);
        Assert.Equal(["include/common.fake", "src/x.fake"], scoped.Items.Select(item => item.Path));
        // A changed file without a compile command cannot be analysed.
        var unlisted = await RunOneAsync("fake", changed: ["src/unlisted.fake"]);
        Assert.Equal(("ok", 0), (unlisted.Status, unlisted.AnalyzedFiles));

        Write("compile_commands.json", """[{"directory":"build","file":"x.fake"}]""");
        var malformed = await RunOneAsync("fake");
        Assert.Equal(("failed", "compile_commands.json entry 0 has no \"command\" string."), (malformed.Status, malformed.Message));
        File.Delete(Path.Combine(_layout.Worktree, "compile_commands.json"));
        File.CreateSymbolicLink(Path.Combine(_layout.Worktree, "compile_commands.json"), "/etc/hostname");
        var linked = await RunOneAsync("fake");
        Assert.Equal("failed", linked.Status);
        Assert.Contains("is a link", linked.Message);
    }

    [Fact]
    public async Task LongFileListsStayWithinTheCommandLineBound()
    {
        Publish("fake", Check("lint", "files", ["files", "${files}"]));
        // 1,500 files of about 770-character paths: about 1.1 MiB of arguments, above the 1 MiB argv bound
        // (LanguageProcess.MaximumCommandBytes, half of ARG_MAX), with fewer files than the per-check item bound.
        var directory = string.Join('/', new string('d', 250), new string('e', 250), new string('f', 250));
        var paths = Enumerable.Range(0, 1_500).Select(index => $"src/{directory}/file-{index:D4}.fake").ToArray();
        foreach (var path in paths) Write(path);
        var result = await RunOneAsync("fake");
        Assert.Equal(("ok", true), (result.Status, result.Truncated));
        Assert.InRange(result.AnalyzedFiles!.Value, 500, 1_499);
        Assert.Equal(result.AnalyzedFiles, result.Totals.Warning);
        // Above the 1 MiB argv bound the findings outgrow the reply budget (MaximumReplyBytes, tested on its own),
        // so the reply keeps a path-ordered prefix of them; the totals still count every analyzed file.
        Assert.NotEmpty(result.Items);
        Assert.Equal(paths.Take(result.Items.Count), result.Items.Select(item => item.Path).Order(StringComparer.Ordinal));
        Assert.Contains($"Only the first {result.AnalyzedFiles} files (in path order) were checked", result.Message);

        // Changed files that do not fit one command line become a whole-root run (it replaces every result).
        var scoped = await RunOneAsync("fake", changed: paths);
        Assert.Null(scoped.ScopedPaths);
        Assert.Equal(("ok", true, result.AnalyzedFiles), (scoped.Status, scoped.Truncated, scoped.AnalyzedFiles));
        // A few changed files still run scoped.
        Assert.Equal(paths[..3], (await RunOneAsync("fake", changed: paths[..3])).ScopedPaths);
    }

    [Fact]
    public async Task PreparingTheScratchRemovesWhatTheLastRunLeftWithoutFollowingLinks()
    {
        Publish("fake", Check("probe", "project", ["probe"]));
        Assert.Equal("ok", (await RunOneAsync("fake")).Status);
        var outside = Directory.CreateTempSubdirectory("harness-outside-").FullName;
        try
        {
            var inner = Path.Combine(outside, "inner");
            Directory.CreateDirectory(inner);
            File.SetUnixFileMode(inner, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead);
            File.WriteAllText(Path.Combine(outside, "kept.txt"), "x");
            // The previous run (project code) replaced its TMPDIR with a link to a directory outside the sandbox.
            var temporary = Path.Combine(Scratch("fake.probe"), "tmp");
            Directory.Delete(temporary, recursive: true);
            Directory.CreateSymbolicLink(temporary, outside);
            Assert.Equal("ok", (await RunOneAsync("fake")).Status);
            Assert.Null(new DirectoryInfo(temporary).LinkTarget); // The link went; a fresh TMPDIR took its place.
            Assert.False(Path.Exists(Path.Combine(temporary, "kept.txt")));
            Assert.True(File.Exists(Path.Combine(outside, "kept.txt")));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead, File.GetUnixFileMode(inner));

            // A real TMPDIR with read-only directories and nested links is emptied; link targets stay.
            var readOnly = Path.Combine(temporary, "module", "pkg");
            Directory.CreateDirectory(readOnly);
            File.WriteAllText(Path.Combine(readOnly, "file.go"), "x");
            File.CreateSymbolicLink(Path.Combine(readOnly, "link"), Path.Combine(outside, "kept.txt"));
            Directory.CreateSymbolicLink(Path.Combine(temporary, "dirlink"), outside);
            File.SetUnixFileMode(readOnly, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            File.SetUnixFileMode(Path.GetDirectoryName(readOnly)!, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Assert.Equal("ok", (await RunOneAsync("fake")).Status);
            Assert.False(Path.Exists(Path.Combine(temporary, "module")));
            Assert.False(Path.Exists(Path.Combine(temporary, "dirlink")));
            Assert.True(File.Exists(Path.Combine(outside, "kept.txt")));
            Assert.True(Directory.Exists(inner));
        }
        finally
        {
            File.SetUnixFileMode(Path.Combine(outside, "inner"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task TheEndpointAndClientRunWorktreeChecksAndReportTransportFailures()
    {
        var pack = Publish("fake", Check("lint", "files", ["files", "${files}"]));
        Write("a.fake");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict);
        await using var app = builder.Build();
        app.MapLanguageServerEndpoints(_layout.Workspaces, _runtime.Manager);
        await app.StartAsync(Token);
        var other = _runtime.Publish(LanguagePackTestKit.Manifest("plain", patterns: ["*.plain"]));
        var client = new LanguagePackProjectChecks(new TestPackSource(pack, other), new TestOwnerRuntimes(new TestSidecarRuntime(app.GetTestClient())));
        var reply = await client.RunAsync(_layout.Descriptor(CodingMode.Plan), null, null, Token);
        var result = Assert.Single(reply.Packs); // The pack without checks is not sent.
        Assert.Equal(("fake", "lint", "ok", "1"), (result.Pack, result.Check, result.Status, result.PackVersion));
        Assert.Equal("a.fake", Assert.Single(result.Items).Path);

        reply = await client.RunAsync(_layout.Descriptor(CodingMode.Build), ["fake"], ["a.fake"], TimeSpan.FromSeconds(30), Token);
        Assert.Equal(["a.fake"], Assert.Single(reply.Packs).ScopedPaths);
        reply = await client.RunAsync(_layout.Descriptor(CodingMode.Plan), ["fake"], ["notes.txt"], Token);
        Assert.Equal("skipped", Assert.Single(reply.Packs).Status);

        await Assert.ThrowsAsync<ArgumentException>(() => client.RunAsync(ExecRootDescriptor.Agent(TestWorkspaces.Owner, _layout.AgentId), null, null, Token));
        using var http = app.GetTestClient();
        using var refused = await http.PostAsync("/v1/language/project-check", new StringContent(
            $$"""{"root":{"kind":"agent","agentId":"{{_layout.AgentId}}"},"packs":null,"timeoutSeconds":10}""",
            System.Text.Encoding.UTF8, "application/json"), Token);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);
        using var traversal = await http.PostAsync("/v1/language/project-check", new StringContent(
            $$"""{"root":{"kind":"worktree","agentId":"{{_layout.AgentId}}","projectId":"{{_layout.ProjectId}}","conversationId":"{{_layout.ConversationId}}","mode":"build"},"packs":["fake"],"timeoutSeconds":10,"changedPaths":["../x.fake"]}""",
            System.Text.Encoding.UTF8, "application/json"), Token);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, traversal.StatusCode);

        var unavailable = new LanguagePackProjectChecks(new TestPackSource(pack), new TestOwnerRuntimes(new FailingRuntime()));
        result = Assert.Single((await unavailable.RunAsync(_layout.Descriptor(CodingMode.Build), null, null, Token)).Packs);
        Assert.Equal(("fake", "unavailable"), (result.Pack, result.Status));
        Assert.Contains("project checks are unavailable", result.Message);

        // A passive root (an automatic analysis) finds the Pod stopped and never starts it.
        var stopped = new TestOwnerRuntimes(new FailingRuntime()) { Stopped = true };
        result = Assert.Single((await new LanguagePackProjectChecks(new TestPackSource(pack), stopped)
            .RunAsync(_layout.Descriptor(CodingMode.Plan).IfRunning(), null, null, Token)).Packs);
        Assert.Equal(("fake", "unavailable"), (result.Pack, result.Status));
        Assert.Contains("execution environment is stopped", result.Message);
        Assert.Equal(0, stopped.AcquireAttempts);
    }

    private sealed class FailingRuntime : IExecRuntime
    {
        public Task<T> PostLanguageRuntimeAsync<T>(string path, object request, TimeSpan budget, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout, Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId, ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId, PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset, int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public void RepliesAreFittedToTheTransportBound()
    {
        var items = Enumerable.Range(0, 5_000).Select(index =>
            new ProjectCheckItem($"src/file{index}.fake", index + 1, 1, "warning", new string('é', 300), "lint", "code")).ToArray();
        var results = new List<ProjectCheckResult>
        {
            new("fake", "lint", "ok", 1, null, false, new ProjectCheckTotals(0, 5_000, 0, 0), items),
            new("fake", "small", "ok", 1, null, false, new ProjectCheckTotals(0, 1, 0, 0), items[..1])
        };
        var fitted = LanguagePackProjectChecks.FitReply(results, LanguagePackProjectChecks.MaximumReplyBytes);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new ProjectCheckReply(fitted),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)).Length;
        Assert.InRange(bytes, 1, LanguagePackProjectChecks.MaximumReplyBytes);
        Assert.True(fitted[0].Truncated);
        Assert.Equal(5_000, fitted[0].Totals.Warning);
        Assert.Single(fitted[1].Items);
        Assert.False(fitted[1].Truncated);
    }
}
