using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class GitRunnerTests
{
    private static readonly Dictionary<string, string> Identity = new(StringComparer.Ordinal)
    {
        ["GIT_AUTHOR_NAME"] = "Agent",
        ["GIT_AUTHOR_EMAIL"] = "agent@harness.local",
        ["GIT_AUTHOR_DATE"] = "2026-10-26T12:00:00Z",
        ["GIT_COMMITTER_NAME"] = "Harness",
        ["GIT_COMMITTER_EMAIL"] = "harness@harness.local",
        ["GIT_COMMITTER_DATE"] = "2026-10-26T12:00:00Z"
    };

    private static GitRunRequest Request(ExecRootDescriptor root, params string[] arguments) =>
        new(root, arguments, null, null, 30, Guid.NewGuid());

    [Fact]
    public void RequestValidationAllowsOnlyLocalSubcommandsAndTheFixedEnvironment()
    {
        var agent = Guid.NewGuid();
        var worktree = ExecRootDescriptor.Worktree(TestWorkspaces.Owner, agent, Guid.NewGuid(), Guid.NewGuid(), CodingMode.Build);
        GitRunRequest.Validate(Request(worktree, "status", "--porcelain=v2"));
        GitRunRequest.Validate(Request(ExecRootDescriptor.Project(TestWorkspaces.Owner, agent, Guid.NewGuid()), "init", "--bare"));
        // A squash merge from an isolated subagent's branch and its unmerged-work preview (docs/design/subagents.md).
        GitRunRequest.Validate(Request(worktree, "cherry-pick", "--no-commit", "-m", "1", new string('a', 40)));
        GitRunRequest.Validate(Request(worktree, "merge-tree", "--write-tree", "--no-messages", "--merge-base=" + new string('a', 40), "HEAD", "HEAD"));
        GitRunRequest.Validate(Request(worktree, "commit", "-m", "") with
        {
            Environment = new Dictionary<string, string>(Identity) { ["GIT_INDEX_FILE"] = "harness-index" },
            Stdin = new byte[GitRunRequest.MaximumStdinBytes]
        });

        foreach (var invalid in new[]
                 {
                     Request(ExecRootDescriptor.Agent(TestWorkspaces.Owner, agent), "status"),
                     Request(worktree),
                     Request(worktree, "push", "origin"),
                     Request(worktree, "clone", "https://example.invalid/x"),
                     Request(worktree, "fetch"),
                     Request(worktree, "submodule", "update"),
                     Request(worktree, "-c", "core.hooksPath=x", "status"),
                     Request(worktree, "--git-dir=/workspaces/projects", "status"),
                     Request(worktree, "Status"),
                     Request(worktree, "status", "a\0b"),
                     Request(worktree, "status", new string('x', GitRunRequest.MaximumArgumentLength + 1)),
                     Request(worktree, "status") with { TimeoutSeconds = 0 },
                     Request(worktree, "status") with { TimeoutSeconds = GitRunRequest.MaximumTimeoutSeconds + 1 },
                     Request(worktree, "status") with { ExecutionId = Guid.Empty },
                     Request(worktree, "hash-object") with { Stdin = new byte[GitRunRequest.MaximumStdinBytes + 1] },
                     Request(worktree, "status") with { Environment = new Dictionary<string, string> { ["GIT_DIR"] = "/x" } },
                     Request(worktree, "status") with { Environment = new Dictionary<string, string> { ["HOME"] = "/x" } },
                     Request(worktree, "status") with { Environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = "../index" } },
                     Request(worktree, "status") with { Environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = "/tmp/index" } },
                     Request(worktree, "status") with { Environment = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = "a//b" } },
                     Request(worktree, "status") with { Environment = new Dictionary<string, string> { ["GIT_AUTHOR_NAME"] = "a\nb" } },
                     Request(worktree, "status") with { Environment = new Dictionary<string, string> { ["GIT_AUTHOR_NAME"] = "" } },
                     Request(worktree, "status") with
                     {
                         Environment = new Dictionary<string, string> { ["GIT_AUTHOR_NAME"] = new string('n', GitRunRequest.MaximumEnvironmentValueLength + 1) }
                     },
                     new GitRunRequest(worktree, ["status", .. Enumerable.Repeat("x", GitRunRequest.MaximumArguments)], null, null, 30, Guid.NewGuid())
                 })
            Assert.Throws<ArgumentException>(() => GitRunRequest.Validate(invalid));
    }

    // Writers the server never issues are refused like transports, whatever the root.
    [Theory]
    [InlineData("am")]
    [InlineData("apply")]
    [InlineData("bundle")]
    [InlineData("checkout")]
    [InlineData("commit-graph")]
    [InlineData("format-patch")]
    [InlineData("maintenance")]
    [InlineData("merge-file")]
    [InlineData("mv")]
    [InlineData("notes")]
    [InlineData("pack-refs")]
    [InlineData("prune")]
    [InlineData("prune-packed")]
    [InlineData("reflog")]
    [InlineData("repack")]
    [InlineData("rerere")]
    [InlineData("revert")]
    [InlineData("rm")]
    [InlineData("stash")]
    [InlineData("switch")]
    [InlineData("tag")]
    [InlineData("update-index")]
    public void SubcommandsTheServerNeverIssuesAreRefused(string subcommand)
    {
        var agent = Guid.NewGuid();
        foreach (var root in new[]
                 {
                     ExecRootDescriptor.Worktree(TestWorkspaces.Owner, agent, Guid.NewGuid(), Guid.NewGuid(), CodingMode.Build),
                     ExecRootDescriptor.Project(TestWorkspaces.Owner, agent, Guid.NewGuid())
                 })
        {
            var refused = Assert.Throws<ArgumentException>(() => GitRunRequest.Validate(Request(root, subcommand)));
            Assert.Equal("Git subcommand is not supported by the sandboxed runner.", refused.Message);
        }
    }

    [Fact]
    public void HardenedArgumentsAndEnvironmentNeverDiscoverRepositoriesOrUserConfiguration()
    {
        Assert.Equal(["-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false", "-c", "gc.auto=0",
            "-c", "maintenance.auto=false", "-c", "core.quotePath=false", "-c", "protocol.allow=never", "diff", "--no-ext-diff", "--no-textconv", "--stat", "HEAD"],
            GitRunner.BuildArguments(["diff", "--stat", "HEAD"]));
        Assert.Equal(["blame", "--no-textconv", "f"], GitRunner.BuildArguments(["blame", "f"])[12..]);
        Assert.Equal(["status"], GitRunner.BuildArguments(["status"])[12..]);

        var root = new PreparedSandboxRoot(ExecRootDescriptor.Worktree(TestWorkspaces.Owner, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CodingMode.Build),
            "/workspaces/projects/p/worktrees/c", new([new("/workspaces/projects/p", ExecSandboxAccess.ReadWrite)], []),
            "/workspaces/projects/p/repo.git/worktrees/c", "/workspaces/projects/p/repo.git", "/workspaces/projects/p/worktrees/c");
        var startInfo = new ProcessStartInfo();
        startInfo.Environment["SECRET"] = "inherited";
        GitRunner.ApplyEnvironment(startInfo, root, new Dictionary<string, string>(Identity) { ["GIT_INDEX_FILE"] = "harness-index" });
        Assert.False(startInfo.Environment.ContainsKey("SECRET"));
        Assert.Equal("/workspaces/projects/p/repo.git/worktrees/c", startInfo.Environment["GIT_DIR"]);
        Assert.Equal("/workspaces/projects/p/repo.git", startInfo.Environment["GIT_COMMON_DIR"]);
        Assert.Equal("/workspaces/projects/p/worktrees/c", startInfo.Environment["GIT_WORK_TREE"]);
        Assert.Equal("/workspaces/projects/p/repo.git/worktrees/c/harness-index", startInfo.Environment["GIT_INDEX_FILE"]);
        Assert.Equal("1", startInfo.Environment["GIT_CONFIG_NOSYSTEM"]);
        Assert.Equal("/dev/null", startInfo.Environment["GIT_CONFIG_GLOBAL"]);
        Assert.Equal(GitRunner.IsolatedHome, startInfo.Environment["HOME"]);
        Assert.Equal(GitRunner.IsolatedHome, startInfo.Environment["XDG_CONFIG_HOME"]);
        Assert.Equal(ExecTool.SystemPath, startInfo.Environment["PATH"]);
        Assert.Equal("Agent", startInfo.Environment["GIT_AUTHOR_NAME"]);
        Assert.Throws<InvalidOperationException>(() =>
            GitRunner.ApplyEnvironment(new ProcessStartInfo(), root with { GitDirectory = null }, null));
    }

    [Fact]
    public void ResultValidationRequiresIdentityBoundsAndSettlement()
    {
        var fence = new ExecFileFence(Guid.NewGuid(), 1);
        var id = Guid.NewGuid();
        var valid = new GitRunResult("succeeded", 0, [1], [], false, false, 5, ProcessSettlementConfirmed: true, Fence: fence, ExecutionId: id);
        GitRunResult.Validate(valid, fence, id);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var wire = JsonSerializer.Deserialize<GitRunResult>(JsonSerializer.Serialize(valid, web), web)!;
        Assert.Equal(valid.Stdout, wire.Stdout);
        GitRunResult.Validate(wire, fence, id);
        foreach (var invalid in new[]
                 {
                     valid with { Fence = new(fence.RuntimeInstanceId, 2) }, valid with { ExecutionId = Guid.NewGuid() },
                     valid with { ExitCode = 1 }, valid with { Status = "failed" }, valid with { Status = "timed_out" },
                     valid with { Status = "unknown" }, valid with { Stdout = new byte[GitRunResult.MaximumStdoutBytes + 1] },
                     valid with { Stderr = new byte[GitRunResult.MaximumStderrBytes + 1] }, valid with { DurationMilliseconds = -1 }
                 })
            Assert.Throws<JsonException>(() => GitRunResult.Validate(invalid, fence, id));
        Assert.Contains("unconfirmed", Assert.Throws<InvalidOperationException>(() =>
            GitRunResult.Validate(valid with { ProcessSettlementConfirmed = false }, fence, id)).Message);
    }

    [Fact]
    public async Task ClientValidatesBeforeTransportAndSendsATypedRequest()
    {
        var runtime = new CapturingRuntime();
        var client = new GitRunnerClient(new TestOwnerRuntimes(runtime));
        var root = ExecRootDescriptor.Worktree(TestWorkspaces.Owner, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), CodingMode.Build);

        var result = await client.RunAsync(root, ["hash-object", "--stdin"], Identity, "data"u8.ToArray(),
            TimeSpan.FromSeconds(2.5), TestContext.Current.CancellationToken);
        Assert.Equal("succeeded", result.Status);
        var request = Assert.Single(runtime.Requests);
        Assert.Equal(root, request.Root);
        Assert.Equal(["hash-object", "--stdin"], request.Arguments);
        Assert.Equal("data"u8.ToArray(), request.Stdin);
        Assert.Equal(3, request.TimeoutSeconds);
        Assert.NotEqual(Guid.Empty, request.ExecutionId);

        await Assert.ThrowsAsync<ArgumentException>(() => client.RunAsync(root, ["push"], cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.RunAsync(root, ["status"],
            timeout: TimeSpan.FromHours(1), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(runtime.Requests);
        await Assert.ThrowsAsync<NotSupportedException>(() => new GitRunnerClient(new TestOwnerRuntimes(new NoopExecRuntime()))
            .RunAsync(root, ["status"], cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ManagedRunnerSetsUpAProjectWorktreeAndCommitsWithoutAgentHooks()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable),
            "Sandboxed git needs Linux Landlock and /usr/bin/git.");
        using var layout = new ProjectLayoutFixture();
        var token = TestContext.Current.CancellationToken;
        var setup = ExecSandboxRoots.Prepare(layout.Workspaces, layout.Setup);
        await Succeeded(setup, "init", "--bare", "--initial-branch=main");
        Assert.True(File.Exists(Path.Combine(layout.Repository, "HEAD")));
        await Succeeded(setup, "config", "gc.worktreePruneExpire", "never");
        var blob = Text(await Succeeded(setup, new GitCall("hash-object", ["-w", "--stdin"], "seed\n"u8.ToArray())));
        var tree = Text(await Succeeded(setup, new GitCall("mktree", [], Encoding.UTF8.GetBytes($"100644 blob {blob}\tREADME\n"))));
        var commit = Text(await Succeeded(setup, new GitCall("commit-tree", [tree, "-m", "seed"], null, Identity)));
        await Succeeded(setup, "update-ref", "refs/heads/main", commit);
        await Succeeded(setup, "worktree", "add", "-b", "harness/conversation", layout.Worktree, "main");
        await Succeeded(setup, "worktree", "lock", layout.Worktree);
        await File.WriteAllTextAsync(Path.Combine(layout.Repository, "info", "exclude"),
            "/.harness/exec-output/\n/.harness/exec-jobs/\n/.harness/inbox/\n/.home/\n/.tmp/\n/.tools/\n", token);

        var hookMarker = Path.Combine(layout.Root, "hook-ran");
        var hook = Path.Combine(layout.Repository, "hooks", "pre-commit");
        await File.WriteAllTextAsync(hook, $"#!/bin/sh\ntouch '{hookMarker}'\n", token);
#pragma warning disable CA1416 // Skipped above unless Linux.
        File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416

        var build = ExecSandboxRoots.Prepare(layout.Workspaces, layout.Descriptor(CodingMode.Build));
        Assert.Equal("seed\n", await File.ReadAllTextAsync(Path.Combine(layout.Worktree, "README"), token));
        await File.WriteAllTextAsync(Path.Combine(layout.Worktree, "change.txt"), "agent change\n", token);
        var status = Text(await Succeeded(build, "status", "--porcelain"));
        Assert.Equal("?? change.txt", status);
        await Succeeded(build, "add", "-A");
        await Succeeded(build, new GitCall("commit", ["-m", "Agent: change"], null, Identity));
        Assert.False(File.Exists(hookMarker), "Agent-writable hooks must not run for Harness git.");
        Assert.Equal("harness/conversation", Text(await Succeeded(build, "rev-parse", "--abbrev-ref", "HEAD")));
        Assert.Equal("Agent: change", Text(await Succeeded(build, "log", "-1", "--format=%s")));
        Assert.Equal("Agent <agent@harness.local>", Text(await Succeeded(build, "log", "-1", "--format=%an <%ae>")));

        // A private snapshot index never moves the conversation's own index.
        await File.WriteAllTextAsync(Path.Combine(layout.Worktree, "snapshot.txt"), "snap\n", token);
        var snapshotIndex = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = "harness-index" };
        await Succeeded(build, new GitCall("read-tree", ["HEAD"], null, snapshotIndex));
        await Succeeded(build, new GitCall("add", ["-A"], null, snapshotIndex));
        var snapshotTree = Text(await Succeeded(build, new GitCall("write-tree", [], null, snapshotIndex)));
        Assert.Contains("snapshot.txt", Text(await Succeeded(build, "ls-tree", "--name-only", snapshotTree)));
        Assert.True(File.Exists(Path.Combine(layout.Administration, "harness-index")));
        Assert.Equal("?? snapshot.txt", Text(await Succeeded(build, "status", "--porcelain")));

        var large = new byte[GitRunResult.MaximumStdoutBytes + 4096];
        Random.Shared.NextBytes(large);
        var largeBlob = Text(await Succeeded(build, new GitCall("hash-object", ["-w", "--stdin"], large)));
        var read = await Succeeded(build, "cat-file", "blob", largeBlob);
        Assert.True(read.StdoutTruncated);
        Assert.Equal(large.AsSpan(0, GitRunResult.MaximumStdoutBytes).ToArray(), read.Stdout);

        var failed = await GitRunner.ExecuteAsync(build, Request(build.Descriptor, "rev-parse", "--verify", "refs/heads/absent"),
            token, useTrustedLauncher: false);
        Assert.Equal("failed", failed.Status);
        Assert.NotEqual(0, failed.ExitCode);
        Assert.True(failed.ProcessSettlementConfirmed);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GitRunner.ExecuteAsync(build, Request(build.Descriptor, "status"), cancelled.Token, useTrustedLauncher: false));
    }

    [Fact]
    public async Task ManagedRunnerKeepsPlanModeHistoryReadOnly()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || !File.Exists(ExecSandbox.GitExecutable),
            "Sandboxed git needs Linux Landlock and /usr/bin/git.");
        var parent = ProjectLayoutFixture.ConfinementParent();
        Assert.SkipWhen(parent is null, "Confinement fixtures need a checkout outside /tmp and /dev/shm.");
        using var layout = new ProjectLayoutFixture(parent);
        var token = TestContext.Current.CancellationToken;
        var setup = ExecSandboxRoots.Prepare(layout.Workspaces, layout.Setup);
        await Succeeded(setup, "init", "--bare", "--initial-branch=main");
        var tree = Text(await Succeeded(setup, new GitCall("mktree", [], null)));
        var commit = Text(await Succeeded(setup, new GitCall("commit-tree", [tree, "-m", "seed"], null, Identity)));
        await Succeeded(setup, "update-ref", "refs/heads/main", commit);
        await Succeeded(setup, "worktree", "add", "-b", "harness/plan", layout.Worktree, "main");

        var plan = ExecSandboxRoots.Prepare(layout.Workspaces, layout.Descriptor(CodingMode.Plan));
        Assert.Equal("harness/plan", Text(await Succeeded(plan, "rev-parse", "--abbrev-ref", "HEAD")));
        var refused = await GitRunner.ExecuteAsync(plan, Request(plan.Descriptor, "commit", "--allow-empty", "-m", "plan") with
        { Environment = Identity }, token, useTrustedLauncher: false);
        Assert.Equal("failed", refused.Status);
        Assert.Equal(commit, Text(await Succeeded(plan, "rev-parse", "HEAD")));
        var escaped = await GitRunner.ExecuteAsync(setup, Request(setup.Descriptor, "init", "--bare",
            Path.Combine(layout.Root, "projects", Guid.NewGuid().ToString("D"), "repo.git")), token, useTrustedLauncher: false);
        Assert.Equal("failed", escaped.Status);
    }

    private sealed record GitCall(string Subcommand, string[] Arguments, byte[]? Stdin, IReadOnlyDictionary<string, string>? Environment = null);

    private static Task<GitRunResult> Succeeded(PreparedSandboxRoot root, params string[] arguments) =>
        Succeeded(root, new GitCall(arguments[0], arguments[1..], null));

    private static async Task<GitRunResult> Succeeded(PreparedSandboxRoot root, GitCall call)
    {
        var result = await GitRunner.ExecuteAsync(root,
            new GitRunRequest(root.Descriptor, [call.Subcommand, .. call.Arguments], call.Environment, call.Stdin, 60, Guid.NewGuid()),
            TestContext.Current.CancellationToken, useTrustedLauncher: false);
        Assert.True(result.Status == "succeeded",
            $"git {call.Subcommand} {string.Join(' ', call.Arguments)}: {result.Status} {result.ExitCode} {Encoding.UTF8.GetString(result.Stderr)} {result.Error}");
        Assert.True(result.ProcessSettlementConfirmed);
        return result;
    }

    private static string Text(GitRunResult result) => Encoding.UTF8.GetString(result.Stdout).Trim();

    private sealed class CapturingRuntime : IExecRuntime
    {
        internal List<GitRunRequest> Requests { get; } = [];

        public Task<GitRunResult> RunGitAsync(GitRunRequest request, CancellationToken token)
        {
            Requests.Add(request);
            return Task.FromResult(new GitRunResult("succeeded", 0, [], [], false, false, 1, ProcessSettlementConfirmed: true));
        }

        public Task<ExecTool.ExecResult> ExecuteAsync(ExecRootDescriptor root, Guid runId, string command, TimeSpan timeout,
            Guid executionId, CancellationToken cancellationToken, int maximumOutputBytes = ExecTool.MaxOutputBytes) => throw new NotSupportedException();
        public Task<InteractiveResult> ExecuteInteractiveAsync(ExecRootDescriptor root, Guid runId,
            ExecInteractiveTool.Arguments arguments, int? activeSessionLimit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<PlaywrightPageResult> ExecutePlaywrightAsync(Guid agentId, Guid runId, Guid conversationId,
            PlaywrightPageTool.Arguments arguments, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<InteractiveResult> ReadInteractiveAsync(Guid agentId, Guid runId, Guid sessionId, long offset,
            int waitSeconds, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<InteractiveSessionSummary>> ListInteractiveSessionsAsync(Guid agentId, Guid runId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CloseInteractiveSessionsAsync(Guid agentId, Guid runId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task CloseAllInteractiveSessionsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
