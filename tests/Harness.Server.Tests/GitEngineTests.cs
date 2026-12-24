using System.Text;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Runs sandboxed git in-process through the managed sandbox path (GitRunner + ExecSandboxRoots),
/// exactly as the sidecar's /v1/git endpoint does, with the fixture root as the workspace volume.
/// </summary>
internal sealed class ManagedGitRuntime(WorkspaceSettings workspaces) : IExecRuntime
{
    // Like NoopExecRuntime: no browser processes are owned, proven by an explicit empty catalogue,
    // so conversation deletion can settle.
    private readonly ExecFileFence _browserFixtureFence = new(Guid.NewGuid(), 0);
    public ExecFileFence? FileExecutionFence => _browserFixtureFence;
    public Task<PlaywrightOwnershipCatalog> GetPlaywrightOwnershipAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new PlaywrightOwnershipCatalog(_browserFixtureFence, []));

    /// <summary>Every git argv run, in order (tests observe which work was repeated).</summary>
    internal System.Collections.Concurrent.ConcurrentQueue<IReadOnlyList<string>> Calls { get; } = new();

    /// <summary>When set and returning a result, that result replaces the git run (failure injection).</summary>
    internal Func<IReadOnlyList<string>, GitRunResult?>? Intercept { get; set; }

    public async Task<GitRunResult> RunGitAsync(GitRunRequest request, CancellationToken token)
    {
        GitRunRequest.Validate(request);
        Calls.Enqueue(request.Arguments);
        if (Intercept?.Invoke(request.Arguments) is { } injected) return injected;
        var root = ExecSandboxRoots.Prepare(workspaces.EnsureOwner(request.Root.OwnerUserId), request.Root);
        return await GitRunner.ExecuteAsync(root, request, token, useTrustedLauncher: false);
    }

    public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout,
        Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
    public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId,
        ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    /// <summary>When set, answers browser actions (a stand-in for the owner runtime's Playwright CLI).</summary>
    internal Func<PlaywrightPageTool.Arguments, PlaywrightPageResult>? Playwright { get; set; }

    public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
        PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) =>
        Playwright is { } playwright ? Task.FromResult(playwright(arguments)) : throw new NotSupportedException();
    public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset,
        int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
    public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId,
        CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<InteractiveSessionSummary>>([]);
    public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class ControlledClock(DateTimeOffset start) : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A workspace volume with one bare project repository and its worktrees, driven through the engine.</summary>
internal sealed class EngineFixture : IDisposable
{
    internal EngineFixture()
    {
        _managed = Path.Combine(ProjectLayoutFixture.ConfinementParent() ?? Path.GetTempPath(), "harness-engine-" + Guid.NewGuid().ToString("N"));
        Workspaces = TestWorkspaces.Create(_managed);
        Root = Workspaces.EnsureOwner(TestWorkspaces.Owner).RootPath;
        Runtime = new(Workspaces);
        Engine = new(new GitRunnerClient(new TestOwnerRuntimes(Runtime)), Clock);
    }

    private readonly string _managed;
    internal string Root { get; }
    internal WorkspaceSettings Workspaces { get; }
    internal ManagedGitRuntime Runtime { get; }
    internal ControlledClock Clock { get; } = new(new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero));
    internal GitEngine Engine { get; }
    internal Guid AgentId { get; } = Guid.NewGuid();
    internal Guid ProjectId { get; } = Guid.NewGuid();
    internal ExecRootDescriptor Project => ExecRootDescriptor.Project(TestWorkspaces.Owner, AgentId, ProjectId);
    internal string ProjectPath => Path.Combine(Root, "projects", ProjectId.ToString("D"));
    internal string Repository => Path.Combine(ProjectPath, "repo.git");

    internal ExecRootDescriptor Build(Guid conversation) => ExecRootDescriptor.Worktree(TestWorkspaces.Owner, AgentId, ProjectId, conversation, CodingMode.Build);
    internal string Worktree(Guid conversation) => Path.Combine(ProjectPath, "worktrees", conversation.ToString("D"));
    internal string Administration(Guid conversation) => Path.Combine(Repository, "worktrees", conversation.ToString("D"));

    internal async Task<string> InitializeAsync(CancellationToken token)
    {
        await Engine.InitializeRepositoryAsync(Project, "main", token);
        // The file project creation writes (CodingService.WriteRepositoryExclude).
        CodingService.WriteRepositoryExclude(Root, ProjectId);
        return await Engine.CreateInitialCommitAsync(Project, "main", "Initialize test", token);
    }

    internal async Task<Guid> AddConversationAsync(string branch, string start, CancellationToken token)
    {
        var conversation = Guid.NewGuid();
        await Engine.AddWorktreeAsync(Project, conversation, branch, start, token);
        return conversation;
    }

    internal async Task<string> Git(ExecRootDescriptor root, CancellationToken token, params string[] arguments)
    {
        var result = await Engine.RunAsync(root, arguments, Engine.HarnessIdentity(), token: token);
        Assert.True(result.Status == "succeeded", $"git {string.Join(' ', arguments)}: {Encoding.UTF8.GetString(result.Stderr)} {result.Error}");
        return Encoding.UTF8.GetString(result.Stdout).Trim();
    }

    public void Dispose()
    {
        if (!Directory.Exists(_managed)) return;
        foreach (var file in Directory.EnumerateFileSystemEntries(_managed, "*", SearchOption.AllDirectories))
            if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_managed, recursive: true);
    }
}

public sealed class GitEngineTests : IDisposable
{
    private readonly EngineFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private static void SkipWithoutGit() =>
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable), "Sandboxed git needs Linux Landlock and /usr/bin/git.");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ProjectSetupConfiguresTheRepositoryAndWorktreesAreLockedOnTheirOwnBranch()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        Assert.True(GitEngine.IsSha(initial));
        Assert.Equal("never", await _fixture.Git(_fixture.Project, Token, "config", "gc.worktreePruneExpire"));
        Assert.Equal("0", await _fixture.Git(_fixture.Project, Token, "config", "gc.auto"));
        Assert.Equal("Harness <harness@harness.local>", await _fixture.Git(_fixture.Project, Token, "log", "-1", "--format=%cn <%ce>", "main"));
        var conversation = await _fixture.AddConversationAsync("harness/first-1234abcd", initial, Token);
        var build = _fixture.Build(conversation);
        Assert.Equal("refs/heads/harness/first-1234abcd", await _fixture.Engine.CurrentBranchAsync(build, Token));
        Assert.True(File.Exists(Path.Combine(_fixture.Administration(conversation), "locked")));
        // Runtime directories the sandbox creates are excluded, so the new worktree is clean.
        var (entries, _) = await _fixture.Engine.StatusAsync(build, 10, Token);
        Assert.Empty(entries);
        await _fixture.Engine.RemoveWorktreeAsync(_fixture.Project, conversation, Token);
        Assert.False(Directory.Exists(_fixture.Worktree(conversation)));
        await _fixture.Engine.RemoveWorktreeAsync(_fixture.Project, conversation, Token); // Idempotent.
    }

    [Fact]
    public async Task BranchTipsAndAheadBehindAreReadInBoundedCallsAtTheCountedCommits()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        var first = await _fixture.AddConversationAsync("harness/first-1234abcd", initial, Token);
        await _fixture.AddConversationAsync("harness/second-1234abcd", initial, Token);
        var build = _fixture.Build(first);
        await File.WriteAllTextAsync(Path.Combine(_fixture.Worktree(first), "a.txt"), "a\n", Token);
        await _fixture.Git(build, Token, "add", "a.txt");
        await _fixture.Git(build, Token, "commit", "-q", "-m", "one");
        await _fixture.Git(build, Token, "commit", "-q", "--allow-empty", "-m", "two");
        // main moves on by one commit the branches lack.
        var tree = await _fixture.Git(_fixture.Project, Token, "rev-parse", "main^{tree}");
        var main = await _fixture.Engine.CommitTreeAsync(_fixture.Project, tree, [initial], "upstream", _fixture.Engine.HarnessIdentity(), Token);
        await _fixture.Engine.MoveRefAsync(_fixture.Project, "refs/heads/main", main, initial, Token);

        var tips = await _fixture.Engine.BranchTipsAsync(_fixture.Project, "main", Token);
        Assert.Equal(["refs/heads/harness/first-1234abcd", "refs/heads/harness/second-1234abcd", "refs/heads/main"], tips.Keys.Order());
        Assert.Equal(main, tips["refs/heads/main"]);
        var counts = await _fixture.Engine.AheadBehindAsync(_fixture.Project, main,
            ["refs/heads/harness/first-1234abcd", "refs/heads/harness/second-1234abcd", "refs/heads/harness/gone-1234abcd"], Token);
        Assert.Equal((tips["refs/heads/harness/first-1234abcd"], 2, 1), counts["refs/heads/harness/first-1234abcd"]);
        Assert.Equal((initial, 0, 1), counts["refs/heads/harness/second-1234abcd"]);
        Assert.False(counts.ContainsKey("refs/heads/harness/gone-1234abcd"), "a missing ref is absent, not zero");
        await Assert.ThrowsAsync<ArgumentException>(() => _fixture.Engine.AheadBehindAsync(_fixture.Project, "main", [], Token));
    }

    [Fact]
    public async Task OrphanImportWorktreeCommitsTheRootCommitOfTheDefaultBranch()
    {
        SkipWithoutGit();
        await _fixture.Engine.InitializeRepositoryAsync(_fixture.Project, "trunk", Token);
        CodingService.WriteRepositoryExclude(_fixture.Root, _fixture.ProjectId);
        var import = Guid.NewGuid();
        await _fixture.Engine.AddOrphanWorktreeAsync(_fixture.Project, import, "trunk", Token);
        var tree = _fixture.Worktree(import);
        await File.WriteAllTextAsync(Path.Combine(tree, "a.txt"), "a\n", Token);
        var (commit, captured) = await _fixture.Engine.CommitImportAsync(_fixture.Build(import), tree, "trunk", "Import", Token);
        await _fixture.Engine.RemoveWorktreeAsync(_fixture.Project, import, Token);
        Assert.Equal(commit, await _fixture.Git(_fixture.Project, Token, "rev-parse", "refs/heads/trunk"));
        Assert.Equal("a.txt", await _fixture.Git(_fixture.Project, Token, "ls-tree", "--name-only", commit));
        Assert.Equal("", await _fixture.Git(_fixture.Project, Token, "log", "--format=%P", "-1", commit));
        Assert.Empty(captured.OmittedFiles);
    }

    [Fact]
    public async Task CaptureIsUnchangedWithoutEditsAndLeavesOutLargeUntrackedFilesWithoutMovingAnything()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        var conversation = await _fixture.AddConversationAsync("harness/capture-1234abcd", initial, Token);
        var build = _fixture.Build(conversation);
        var worktree = _fixture.Worktree(conversation);
        var emptyTree = await _fixture.Engine.TreeOfAsync(build, initial, Token);
        var unchanged = await _fixture.Engine.CaptureTreeAsync(build, worktree, Token);
        Assert.Equal(emptyTree, unchanged.TreeSha);

        await File.WriteAllTextAsync(Path.Combine(worktree, "small.txt"), "small\n", Token);
        Directory.CreateDirectory(Path.Combine(worktree, "data"));
        await File.WriteAllBytesAsync(Path.Combine(worktree, "data", "big.bin"), new byte[GitEngine.LargeFileBytes + 1], Token);
        await File.WriteAllTextAsync(Path.Combine(worktree, ".home", "cache"), "runtime\n", Token);
        var changed = await _fixture.Engine.CaptureTreeAsync(build, worktree, Token);
        Assert.NotEqual(emptyTree, changed.TreeSha);
        Assert.Equal(["data/big.bin"], changed.OmittedFiles);
        Assert.Equal("small.txt", await _fixture.Git(build, Token, "ls-tree", "-r", "--name-only", changed.TreeSha));
        // Neither the branch nor the agent's index moved.
        Assert.Equal(initial, await _fixture.Engine.HeadAsync(build, Token));
        var (status, _) = await _fixture.Engine.StatusAsync(build, 10, Token);
        Assert.Contains(status, entry => entry is ("??", "small.txt"));
        var stats = await _fixture.Engine.DiffStatsAsync(build, emptyTree, changed.TreeSha, Token);
        Assert.Equal(new GitDiffStats(1, 1, 0), stats);
        Assert.Equal(changed.TreeSha, (await _fixture.Engine.CaptureTreeAsync(build, worktree, Token)).TreeSha);
    }

    [Fact]
    public async Task CaptureLeavesOutDefaultExcludedBuildOutputButKeepsTrackedFilesAndProjectReinclusions()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        var conversation = await _fixture.AddConversationAsync("harness/excludes-1234abcd", initial, Token);
        var build = _fixture.Build(conversation);
        var worktree = _fixture.Worktree(conversation);
        // A file the project already tracks under an excluded name stays tracked, and its edits are captured.
        Directory.CreateDirectory(Path.Combine(worktree, "vendor", "__pycache__"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "vendor", "__pycache__", "keep.cpython-312.pyc"), "v1\n", Token);
        await _fixture.Git(build, Token, "add", "-f", "vendor/__pycache__/keep.cpython-312.pyc");
        await _fixture.Git(build, Token, "commit", "-q", "-m", "vendored cache");
        await File.WriteAllTextAsync(Path.Combine(worktree, "vendor", "__pycache__", "keep.cpython-312.pyc"), "v2\n", Token);

        // What a test run and an install leave in a project without ignore rules (seen in live runs).
        await File.WriteAllTextAsync(Path.Combine(worktree, "app.py"), "print(1)\n", Token);
        foreach (var generated in new[]
                 {
                     "app/__pycache__/app.cpython-312.pyc", "stray.pyc", "legacy.pyo", ".pytest_cache/v/cache/lastfailed",
                     ".mypy_cache/3.12/app.data.json", ".ruff_cache/0.6.0/1", ".venv/pyvenv.cfg",
                     "node_modules/left-pad/index.js", ".DS_Store", "docs/Thumbs.db"
                 })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(worktree, generated))!);
            await File.WriteAllTextAsync(Path.Combine(worktree, generated), "generated\n", Token);
        }
        var captured = await _fixture.Engine.CaptureTreeAsync(build, worktree, Token);
        Assert.Equal("app.py\nvendor/__pycache__/keep.cpython-312.pyc",
            await _fixture.Git(build, Token, "ls-tree", "-r", "--name-only", captured.TreeSha));
        Assert.Equal("v2", await _fixture.Git(build, Token, "cat-file", "blob", captured.TreeSha + ":vendor/__pycache__/keep.cpython-312.pyc"));
        // The agent's own git applies the same rules: status lists no build output either.
        var (status, _) = await _fixture.Engine.StatusAsync(build, 20, Token);
        Assert.Equal(["app.py", "vendor/__pycache__/keep.cpython-312.pyc"], status.Select(entry => entry.Path).Order(StringComparer.Ordinal));

        // The project's .gitignore outranks the defaults: a ! pattern includes node_modules again.
        await File.WriteAllTextAsync(Path.Combine(worktree, ".gitignore"), "!node_modules/\n", Token);
        captured = await _fixture.Engine.CaptureTreeAsync(build, worktree, Token);
        Assert.Equal(".gitignore\napp.py\nnode_modules/left-pad/index.js\nvendor/__pycache__/keep.cpython-312.pyc",
            await _fixture.Git(build, Token, "ls-tree", "-r", "--name-only", captured.TreeSha));
    }

    [Fact]
    public async Task RepositoryExcludeIsBroughtUpToDateAndLeftAloneWhenCurrent()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Workspace descriptors need Linux.");
        var info = Path.Combine(_fixture.Repository, "info");
        Directory.CreateDirectory(info);
        var exclude = Path.Combine(info, "exclude");
        // A project created before the default excludes has only the runtime directories.
        await File.WriteAllTextAsync(exclude, "# Harness runtime directories (not project content)\n/.home/\n", Token);
        CodingService.WriteRepositoryExclude(_fixture.Root, _fixture.ProjectId);
        Assert.Equal(GitEngine.RepositoryExclude, await File.ReadAllTextAsync(exclude, Token));
        Assert.Contains("\n__pycache__/\n", GitEngine.RepositoryExclude, StringComparison.Ordinal);
        Assert.Contains("\n/.home/\n", GitEngine.RepositoryExclude, StringComparison.Ordinal);

        // Current content is not rewritten (same inode, same timestamp).
        var stamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(exclude, stamp);
        CodingService.WriteRepositoryExclude(_fixture.Root, _fixture.ProjectId);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(exclude));
        Assert.Empty(Directory.GetFiles(info, ".exclude-*"));
    }

    [Fact]
    public async Task RestoreRewritesOnlyDifferingPathsAndRemovesFilesAbsentFromTheSource()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        var conversation = await _fixture.AddConversationAsync("harness/restore-1234abcd", initial, Token);
        var build = _fixture.Build(conversation);
        var worktree = _fixture.Worktree(conversation);
        await File.WriteAllTextAsync(Path.Combine(worktree, "keep.txt"), "v1\n", Token);
        await File.WriteAllTextAsync(Path.Combine(worktree, "edit.txt"), "v1\n", Token);
        var first = await _fixture.Engine.CaptureTreeAsync(build, worktree, Token);
        var firstCommit = await _fixture.Engine.CommitTreeAsync(build, first.TreeSha, [initial], "first", _fixture.Engine.HarnessIdentity(), Token);
        var keepTime = File.GetLastWriteTimeUtc(Path.Combine(worktree, "keep.txt"));

        await File.WriteAllTextAsync(Path.Combine(worktree, "edit.txt"), "v2\n", Token);
        await File.WriteAllTextAsync(Path.Combine(worktree, "added.txt"), "new\n", Token);
        await File.WriteAllBytesAsync(Path.Combine(worktree, "huge.bin"), new byte[GitEngine.LargeFileBytes + 1], Token);
        var current = await _fixture.Engine.CaptureTreeAsync(build, worktree, Token);
        var changed = await _fixture.Engine.ChangedPathsAsync(build, first.TreeSha, current.TreeSha, null, Token);
        Assert.Equal(["added.txt", "edit.txt"], changed.Order(StringComparer.Ordinal));
        await _fixture.Engine.RestorePathsAsync(build, firstCommit, changed, Token);

        Assert.Equal("v1\n", await File.ReadAllTextAsync(Path.Combine(worktree, "edit.txt"), Token));
        Assert.False(File.Exists(Path.Combine(worktree, "added.txt")));
        Assert.True(File.Exists(Path.Combine(worktree, "huge.bin")), "Omitted untracked files are never removed.");
        Assert.Equal(keepTime, File.GetLastWriteTimeUtc(Path.Combine(worktree, "keep.txt")));
        Assert.Equal(first.TreeSha, (await _fixture.Engine.CaptureTreeAsync(build, worktree, Token)).TreeSha);

        // A path filter restores only that path.
        await File.WriteAllTextAsync(Path.Combine(worktree, "edit.txt"), "v3\n", Token);
        await File.WriteAllTextAsync(Path.Combine(worktree, "keep.txt"), "v3\n", Token);
        current = await _fixture.Engine.CaptureTreeAsync(build, worktree, Token);
        changed = await _fixture.Engine.ChangedPathsAsync(build, first.TreeSha, current.TreeSha, ["edit.txt"], Token);
        Assert.Equal(["edit.txt"], changed);
        await _fixture.Engine.RestorePathsAsync(build, firstCommit, changed, Token);
        Assert.Equal("v1\n", await File.ReadAllTextAsync(Path.Combine(worktree, "edit.txt"), Token));
        Assert.Equal("v3\n", await File.ReadAllTextAsync(Path.Combine(worktree, "keep.txt"), Token));
    }

    // An unpacked archive can leave names in a legacy encoding; one must not fail the rewind of every other file.
    [Fact]
    public async Task RestoreHandlesAFileNameThatIsNotUtf8AndDiffsNameFilesAsTheyAre()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        var conversation = await _fixture.AddConversationAsync("harness/names-1234abcd", initial, Token);
        var build = _fixture.Build(conversation);
        var worktree = _fixture.Worktree(conversation);
        var from = await _fixture.Engine.TreeOfAsync(build, initial, Token);
        await File.WriteAllTextAsync(Path.Combine(worktree, "größe.txt"), "new\n", Token);
        var copy = System.Diagnostics.Process.Start("/bin/bash", ["-c", "cp \"$1/größe.txt\" \"$1/\"$'gr\\xf6\\xdfe.txt'", "bash", worktree]);
        await copy.WaitForExitAsync(Token);
        Assert.Equal(0, copy.ExitCode);
        var current = await _fixture.Engine.CaptureTreeAsync(build, worktree, Token);
        var (diff, _) = await _fixture.Engine.DiffAsync(build, from, current.TreeSha, null, statOnly: false, 4096, Token);
        Assert.Contains("diff --git a/größe.txt b/größe.txt", diff);

        var changed = await _fixture.Engine.ChangedPathsAsync(build, from, current.TreeSha, null, Token);
        Assert.Equal(2, changed.Count);
        await _fixture.Engine.RestorePathsAsync(build, initial, changed, Token);
        Assert.Empty(Directory.GetFiles(worktree, "gr*"));
    }

    [Fact]
    public async Task ARevisionThatCouldNotBeReadIsAnErrorNotAMissingOne()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        Assert.Null(await _fixture.Engine.ResolveAsync(_fixture.Project, "refs/heads/gone", Token));
        Assert.Null(await _fixture.Engine.ResolveAsync(_fixture.Project, "0123456789abcdef0123456789abcdef01234567^{commit}", Token));
        _fixture.Runtime.Intercept = _ => new GitRunResult("timed_out", null, [], [], false, false, 1, "Git exceeded its timeout.", true);
        await Assert.ThrowsAsync<GitOperationException>(() => _fixture.Engine.ResolveAsync(_fixture.Project, initial, Token));
    }

    // More conflicts than one git run takes arguments, with a name that git would quote.
    [Fact]
    public async Task SyncContinueResolvesMoreConflictsThanOneRunTakesPaths()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        var branch = await _fixture.AddConversationAsync("harness/many-1234abcd", initial, Token);
        var mainline = await _fixture.AddConversationAsync("harness/mainline-1234abcd", initial, Token);
        var names = Enumerable.Range(0, GitRunRequest.MaximumArguments).Select(index => $"ä{index}.txt").ToArray();
        foreach (var (conversation, text) in new[] { (mainline, "main\n"), (branch, "branch\n") })
        {
            foreach (var name in names) await File.WriteAllTextAsync(Path.Combine(_fixture.Worktree(conversation), name), text, Token);
            await _fixture.Git(_fixture.Build(conversation), Token, "add", "-A");
            await _fixture.Git(_fixture.Build(conversation), Token, "commit", "-q", "-m", text.Trim());
        }
        var build = _fixture.Build(branch);
        await _fixture.Git(_fixture.Build(mainline), Token, "update-ref", "refs/heads/main", "HEAD");
        var administration = _fixture.Administration(branch);
        var identity = _fixture.Engine.AgentIdentity("Agent", _fixture.AgentId);
        var started = await _fixture.Engine.StartSyncAsync(build, administration, "main", merge: false, "harness/many-1234abcd", identity, Token);
        Assert.Equal(names.Length, started.Conflicts.Count);

        foreach (var name in names.Skip(1)) await File.WriteAllTextAsync(Path.Combine(_fixture.Worktree(branch), name), "both\n", Token);
        var marked = await _fixture.Engine.ContinueSyncAsync(build, administration, merge: false, identity, Token);
        Assert.Equal([names[0]], marked.Conflicts);
        await File.WriteAllTextAsync(Path.Combine(_fixture.Worktree(branch), names[0]), "both\n", Token);
        Assert.Equal("completed", (await _fixture.Engine.ContinueSyncAsync(build, administration, merge: false, identity, Token)).Status);
    }

    [Fact]
    public async Task InvariantGuardReportsSwitchedBranchesOperationsLeftInProgressAndARewrittenMain()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        var conversation = await _fixture.AddConversationAsync("harness/guard-1234abcd", initial, Token);
        var build = _fixture.Build(conversation);
        var administration = _fixture.Administration(conversation);
        Assert.Empty(await _fixture.Engine.CheckInvariantsAsync(build, administration, "harness/guard-1234abcd", "main", initial, null, Token));

        // The agent switches branches with its own git; the sandboxed runner does not admit switch.
        var worktree = _fixture.Worktree(conversation);
        FixtureGit.Run(administration, "-C", worktree, "switch", "--quiet", "-c", "other");
        var switched = await _fixture.Engine.CheckInvariantsAsync(build, administration, "harness/guard-1234abcd", "main", initial, null, Token);
        Assert.Equal("branch_switched", Assert.Single(switched).Code);
        Assert.Contains("git switch harness/guard-1234abcd", switched[0].Message);
        FixtureGit.Run(administration, "-C", worktree, "switch", "--quiet", "--detach");
        Assert.Equal("detached_head", Assert.Single(await _fixture.Engine.CheckInvariantsAsync(build, administration,
            "harness/guard-1234abcd", "main", initial, null, Token)).Code);
        FixtureGit.Run(administration, "-C", worktree, "switch", "--quiet", "harness/guard-1234abcd");

        await File.WriteAllTextAsync(Path.Combine(administration, "MERGE_HEAD"), initial + "\n", Token);
        Assert.Equal("operation_in_progress", Assert.Single(await _fixture.Engine.CheckInvariantsAsync(build, administration,
            "harness/guard-1234abcd", "main", initial, null, Token)).Code);
        Assert.Empty(await _fixture.Engine.CheckInvariantsAsync(build, administration, "harness/guard-1234abcd", "main", initial,
            "merge", Token));
        File.Delete(Path.Combine(administration, "MERGE_HEAD"));

        var rewritten = await _fixture.Engine.CreateInitialCommitAsync(_fixture.Project, "elsewhere", "other root", Token);
        await _fixture.Git(build, Token, "update-ref", "refs/heads/main", rewritten);
        var main = Assert.Single(await _fixture.Engine.CheckInvariantsAsync(build, administration, "harness/guard-1234abcd", "main",
            initial, null, Token));
        Assert.Equal("main_rewritten", main.Code);
        Assert.Contains($"git update-ref refs/heads/main {initial}", main.Message);
    }

    private async Task<(Guid Conversation, ExecRootDescriptor Build, string Worktree, string Main)> DivergedAsync(string conflictText)
    {
        var initial = await _fixture.InitializeAsync(Token);
        var conversation = await _fixture.AddConversationAsync("harness/sync-1234abcd", initial, Token);
        var build = _fixture.Build(conversation);
        var worktree = _fixture.Worktree(conversation);
        // Main moves on (as a fetched upstream would) through a second worktree.
        var mainline = await _fixture.AddConversationAsync("harness/mainline-1234abcd", initial, Token);
        var mainBuild = _fixture.Build(mainline);
        await File.WriteAllTextAsync(Path.Combine(_fixture.Worktree(mainline), "shared.txt"), "main\n", Token);
        await _fixture.Git(mainBuild, Token, "add", "-A");
        await _fixture.Git(mainBuild, Token, "commit", "-q", "-m", "main change");
        var mainTip = await _fixture.Engine.HeadAsync(mainBuild, Token);
        await _fixture.Git(mainBuild, Token, "update-ref", "refs/heads/main", mainTip);

        await File.WriteAllTextAsync(Path.Combine(worktree, "shared.txt"), conflictText, Token);
        await _fixture.Git(build, Token, "add", "-A");
        await _fixture.Git(build, Token, "commit", "-q", "-m", "branch change");
        return (conversation, build, worktree, mainTip);
    }

    // A resolution that keeps the base branch's version leaves the stopped commit empty. rebase --continue then failed for
    // good ("could not remove CHERRY_PICK_HEAD": the sandbox keeps packed-refs read-only, so git cannot delete it) and
    // git_sync reported conflicts without files. The server now deletes the stop's CHERRY_PICK_HEAD, git drops the empty
    // commit as it would outside the sandbox, and the outcome says so; no ref an agent can write changes that (a planted
    // refs/harness/removed-pseudoref, the target an earlier fix pointed it at). A merge records its merge commit as is. A
    // conflict still marked is never passed over.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SyncContinueDropsACommitTheResolutionLeftEmpty(bool merge)
    {
        SkipWithoutGit();
        var (conversation, build, worktree, mainTip) = await DivergedAsync("branch\n");
        var administration = _fixture.Administration(conversation);
        var identity = _fixture.Engine.AgentIdentity("Agent", _fixture.AgentId);
        Assert.Equal("conflicts", (await _fixture.Engine.StartSyncAsync(build, administration, "main", merge, "harness/sync-1234abcd",
            identity, Token)).Status);
        Assert.False(File.Exists(Path.Combine(administration, "CHERRY_PICK_HEAD")));
        await _fixture.Git(build, Token, "update-ref", "refs/harness/removed-pseudoref", mainTip);
        var marked = await _fixture.Engine.ContinueSyncAsync(build, administration, merge, identity, Token);
        Assert.Equal(["shared.txt"], marked.Conflicts); // Markers remain: nothing is skipped.
        Assert.True(GitEngine.SyncInProgress(administration, merge));

        await File.WriteAllTextAsync(Path.Combine(worktree, "shared.txt"), "main\n", Token);
        var finished = await _fixture.Engine.ContinueSyncAsync(build, administration, merge, identity, Token);
        Assert.True(finished.Status == "completed", finished.Message);
        Assert.False(GitEngine.SyncInProgress(administration, merge));
        Assert.Equal("refs/heads/harness/sync-1234abcd", await _fixture.Engine.CurrentBranchAsync(build, Token));
        Assert.True(await _fixture.Engine.IsAncestorAsync(build, mainTip, "HEAD", Token));
        Assert.Equal("main\n", await File.ReadAllTextAsync(Path.Combine(worktree, "shared.txt"), Token));
        if (merge) Assert.Null(finished.Message);
        else
        {
            Assert.Contains("dropped", finished.Message, StringComparison.Ordinal);
            Assert.Equal(mainTip, await _fixture.Engine.HeadAsync(build, Token)); // Its only commit is gone.
        }
        Assert.Empty(await _fixture.Engine.CheckInvariantsAsync(build, administration, "harness/sync-1234abcd", "main", null, null, Token));
    }

    [Fact]
    public async Task SyncRebaseReportsConflictsThenContinuesAndAbortRestoresTheBranch()
    {
        SkipWithoutGit();
        var (conversation, build, worktree, mainTip) = await DivergedAsync("branch\n");
        var administration = _fixture.Administration(conversation);
        var identity = _fixture.Engine.AgentIdentity("Agent", _fixture.AgentId);
        var before = await _fixture.Engine.HeadAsync(build, Token);

        var started = await _fixture.Engine.StartSyncAsync(build, administration, "main", merge: false, "harness/sync-1234abcd", identity, Token);
        Assert.Equal("conflicts", started.Status);
        Assert.Equal(["shared.txt"], started.Conflicts);
        var unresolved = await _fixture.Engine.ContinueSyncAsync(build, administration, merge: false, identity, Token);
        Assert.Equal("conflicts", unresolved.Status);
        Assert.Contains("markers", unresolved.Message);

        await _fixture.Engine.AbortSyncAsync(build, administration, merge: false, Token);
        Assert.False(GitEngine.SyncInProgress(administration, merge: false));
        Assert.Empty(await _fixture.Engine.CheckInvariantsAsync(build, administration, "harness/sync-1234abcd", "main", null, null, Token));
        Assert.Equal(before, await _fixture.Engine.HeadAsync(build, Token));

        Assert.Equal("conflicts", (await _fixture.Engine.StartSyncAsync(build, administration, "main", false, "harness/sync-1234abcd",
            identity, Token)).Status);
        await File.WriteAllTextAsync(Path.Combine(worktree, "shared.txt"), "resolved\n", Token);
        var finished = await _fixture.Engine.ContinueSyncAsync(build, administration, merge: false, identity, Token);
        Assert.Equal("completed", finished.Status);
        // The guard sees nothing in progress (CHERRY_PICK_HEAD, which the conflict wrote, outlives it under the sandbox).
        Assert.Empty(await _fixture.Engine.CheckInvariantsAsync(build, administration, "harness/sync-1234abcd", "main", null, null, Token));
        Assert.Equal("refs/heads/harness/sync-1234abcd", await _fixture.Engine.CurrentBranchAsync(build, Token));
        Assert.True(await _fixture.Engine.IsAncestorAsync(build, mainTip, "HEAD", Token));
        Assert.Equal("resolved\n", await File.ReadAllTextAsync(Path.Combine(worktree, "shared.txt"), Token));
        Assert.Equal("up_to_date", (await _fixture.Engine.StartSyncAsync(build, administration, "main", false, "harness/sync-1234abcd",
            identity, Token)).Status);
    }

    [Fact]
    public async Task SyncRebaseAndMergeCompleteCleanlyWithoutConflicts()
    {
        SkipWithoutGit();
        var (conversation, build, worktree, mainTip) = await DivergedAsync("main\n");
        var administration = _fixture.Administration(conversation);
        var identity = _fixture.Engine.AgentIdentity("Agent", _fixture.AgentId);
        // Same content on both sides rebases away cleanly.
        Assert.Equal("completed", (await _fixture.Engine.StartSyncAsync(build, administration, "main", false, "harness/sync-1234abcd",
            identity, Token)).Status);
        Assert.True(await _fixture.Engine.IsAncestorAsync(build, mainTip, "HEAD", Token));

        await File.WriteAllTextAsync(Path.Combine(worktree, "own.txt"), "own\n", Token);
        await _fixture.Git(build, Token, "add", "-A");
        await _fixture.Git(build, Token, "commit", "-q", "-m", "own");
        var mainline = Guid.NewGuid();
        await _fixture.Engine.AddWorktreeAsync(_fixture.Project, mainline, "harness/later-1234abcd", mainTip, Token);
        await File.WriteAllTextAsync(Path.Combine(_fixture.Worktree(mainline), "later.txt"), "later\n", Token);
        await _fixture.Git(_fixture.Build(mainline), Token, "add", "-A");
        await _fixture.Git(_fixture.Build(mainline), Token, "commit", "-q", "-m", "later");
        await _fixture.Git(_fixture.Build(mainline), Token, "update-ref", "refs/heads/main", await _fixture.Engine.HeadAsync(_fixture.Build(mainline), Token));
        var merged = await _fixture.Engine.StartSyncAsync(build, administration, "main", merge: true, "harness/sync-1234abcd", identity, Token);
        Assert.Equal("completed", merged.Status);
        Assert.Equal("Merge main into harness/sync-1234abcd", await _fixture.Git(build, Token, "log", "-1", "--format=%s"));
        Assert.Equal("Agent", await _fixture.Git(build, Token, "log", "-1", "--format=%an"));
    }

    [Fact]
    public async Task ReclamationDeletesOnlyIgnoredContentOfRebuildableDirectories()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        var conversation = await _fixture.AddConversationAsync("harness/reclaim-1234abcd", initial, Token);
        var build = _fixture.Build(conversation);
        var worktree = _fixture.Worktree(conversation);
        await File.WriteAllTextAsync(Path.Combine(worktree, ".gitignore"), "node_modules/\nbuild/out/\ndist/\n", Token);
        Directory.CreateDirectory(Path.Combine(worktree, "node_modules", "pkg"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "node_modules", "pkg", "index.js"), "x\n", Token);
        Directory.CreateDirectory(Path.Combine(worktree, "build", "out"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "build", "out", "a.o"), "o\n", Token);
        await File.WriteAllTextAsync(Path.Combine(worktree, "build", "script.sh"), "tracked\n", Token);
        Directory.CreateDirectory(Path.Combine(worktree, "dist"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "dist", "bundle.js"), "b\n", Token);
        Directory.CreateDirectory(Path.Combine(worktree, "notes"));
        await File.WriteAllTextAsync(Path.Combine(worktree, "notes", "todo.md"), "keep\n", Token);
        await _fixture.Git(build, Token, "add", "-A");
        await _fixture.Git(build, Token, "commit", "-q", "-m", "work");

        var directories = await _fixture.Engine.IgnoredDirectoriesAsync(build, CodingMaintenance.RebuildableDirectories, Token);
        Assert.Equal(["dist", "node_modules"], directories.Order(StringComparer.Ordinal));
        await _fixture.Engine.CleanIgnoredAsync(build, directories, Token);
        Assert.False(Directory.Exists(Path.Combine(worktree, "node_modules")));
        Assert.False(Directory.Exists(Path.Combine(worktree, "dist")));
        Assert.True(File.Exists(Path.Combine(worktree, "build", "out", "a.o")), "build/out is not a rebuildable directory name.");
        Assert.True(File.Exists(Path.Combine(worktree, "build", "script.sh")));
        Assert.True(File.Exists(Path.Combine(worktree, "notes", "todo.md")));
        Assert.True(Directory.Exists(Path.Combine(worktree, ".home")), "Runtime directories are never reclaimed.");
    }

    [Fact]
    public async Task DiffAndShowAreBoundedAtLineBoundariesAndRefsAreDeletedInOneTransaction()
    {
        SkipWithoutGit();
        var initial = await _fixture.InitializeAsync(Token);
        var conversation = await _fixture.AddConversationAsync("harness/diff-1234abcd", initial, Token);
        var build = _fixture.Build(conversation);
        var worktree = _fixture.Worktree(conversation);
        await File.WriteAllTextAsync(Path.Combine(worktree, "long.txt"),
            string.Join('\n', Enumerable.Range(0, 2000).Select(index => $"line {index}")) + "\n", Token);
        var tree = await _fixture.Engine.CaptureTreeAsync(build, worktree, Token);
        var from = await _fixture.Engine.TreeOfAsync(build, initial, Token);
        var (text, truncated) = await _fixture.Engine.DiffAsync(build, from, tree.TreeSha, null, statOnly: false, 2048, Token);
        Assert.True(truncated);
        Assert.True(Encoding.UTF8.GetByteCount(text) <= 2048);
        Assert.EndsWith("\n", text);
        Assert.Contains("long.txt", text);
        var (stat, statTruncated) = await _fixture.Engine.DiffAsync(build, from, tree.TreeSha, null, statOnly: true, 2048, Token);
        Assert.False(statTruncated);
        Assert.DoesNotContain("+line 1", stat);

        var commit = await _fixture.Engine.CommitTreeAsync(build, tree.TreeSha, [initial], "snap", _fixture.Engine.HarnessIdentity(), Token);
        var reference = GitEngine.SnapshotRef(conversation, Guid.NewGuid(), 1);
        await _fixture.Engine.CreateRefAsync(build, reference, commit, Token);
        await Assert.ThrowsAsync<GitOperationException>(() => _fixture.Engine.CreateRefAsync(build, reference, commit, Token));
        var (shown, _) = await _fixture.Engine.ShowAsync(build, commit, statOnly: true, 4096, Token);
        Assert.Contains($"commit {commit}", shown);
        Assert.Contains("1 file changed, 2000 insertions(+)", shown);
        Assert.DoesNotContain("+line 1", shown);
        Assert.Equal([reference], await _fixture.Engine.ListRefsAsync(_fixture.Project, $"refs/harness/snapshots/{conversation:D}/", Token));
        await _fixture.Engine.DeleteRefsAsync(_fixture.Project, [reference, GitEngine.ArchiveRef(conversation)], Token);
        Assert.Empty(await _fixture.Engine.ListRefsAsync(_fixture.Project, "refs/harness/", Token));
        await _fixture.Engine.PackAsync(_fixture.Project, Token);
    }

    [Fact]
    public void ShortStatAndIdentityNamesParseDeterministically()
    {
        Assert.Equal(new GitDiffStats(3, 10, 2), GitEngine.ParseShortStat(" 3 files changed, 10 insertions(+), 2 deletions(-)"));
        Assert.Equal(new GitDiffStats(1, 1, 0), GitEngine.ParseShortStat(" 1 file changed, 1 insertion(+)"));
        Assert.Equal(GitDiffStats.Empty, GitEngine.ParseShortStat(""));
        Assert.Equal("Agent", GitEngine.IdentityName("<>"));
        Assert.Equal("Agent", GitEngine.IdentityName("...'"));
        Assert.Equal("\"Ada\"", GitEngine.IdentityName("\"Ada\""));
        Assert.Equal("Ada x Byron", GitEngine.IdentityName(" Ada <x> Byron "));
    }
}
