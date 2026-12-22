using System.Collections.ObjectModel;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>Disposable project/worktree layout matching ExecutionRootLayout.</summary>
internal sealed class ProjectLayoutFixture : IDisposable
{
    internal ProjectLayoutFixture(string? parent = null)
    {
        Managed = Path.Combine(parent ?? Path.GetTempPath(), "harness-roots-" + Guid.NewGuid().ToString("N"));
        Root = Path.Combine(Managed, WorkspaceSettings.UsersDirectory, TestWorkspaces.Owner.ToString("D"));
        Project = Path.Combine(Root, "projects", ProjectId.ToString("D"));
        Repository = Path.Combine(Project, "repo.git");
        Worktree = Path.Combine(Project, "worktrees", ConversationId.ToString("D"));
        Directory.CreateDirectory(Root);
    }

    internal Guid AgentId { get; } = Guid.NewGuid();
    internal Guid ProjectId { get; } = Guid.NewGuid();
    internal Guid ConversationId { get; } = Guid.NewGuid();
    /// <summary>The managed root, as the server sees it; <see cref="Root"/> is the owner's tree under it.</summary>
    internal string Managed { get; }
    internal string Root { get; }
    internal string Project { get; }
    internal string Repository { get; }
    internal string Worktree { get; }
    /// <summary>This layout as an execution runtime sees it.</summary>
    internal OwnerWorkspace Workspaces => new(Root);
    /// <summary>This layout as the server sees it.</summary>
    internal WorkspaceSettings Settings => TestWorkspaces.Create(Managed);
    internal string Administration => Path.Combine(Repository, "worktrees", ConversationId.ToString("D"));

    internal ExecRootDescriptor Descriptor(CodingMode mode) =>
        ExecRootDescriptor.Worktree(TestWorkspaces.Owner, AgentId, ProjectId, ConversationId, mode);

    internal ExecRootDescriptor Setup => ExecRootDescriptor.Project(TestWorkspaces.Owner, AgentId, ProjectId);

    /// <summary>The directories `git init --bare` and `git worktree add` create.</summary>
    internal void CreateGitLayout()
    {
        foreach (var directory in new[] { Path.Combine(Repository, "objects"), Path.Combine(Repository, "refs"), Administration, Worktree })
            Directory.CreateDirectory(directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(Managed)) Directory.Delete(Managed, recursive: true);
    }

    // Writable policy tests must not live under /tmp or /dev/shm: those are
    // writable system rules and would mask every denial. The test output's
    // ignored bin/ directory is outside them and outside the assembly rule.
    internal static string? ConfinementParent()
    {
        var parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
        return parent.StartsWith("/tmp/", StringComparison.Ordinal) || parent.StartsWith("/dev/shm/", StringComparison.Ordinal)
            ? null : parent;
    }
}

public sealed class ExecSandboxPolicyTests : IDisposable
{
    private readonly ProjectLayoutFixture _layout = new();

    public void Dispose() => _layout.Dispose();

    [Fact]
    public void BuildPolicyGrantsTheWorktreeSharedHistoryAndProjectCaches()
    {
        _layout.CreateGitLayout();
        var prepared = ExecSandboxRoots.Prepare(_layout.Workspaces, _layout.Descriptor(CodingMode.Build));

        Assert.Equal(_layout.Worktree, prepared.WorkingDirectory);
        Assert.Equal(_layout.Administration, prepared.GitDirectory);
        Assert.Equal(_layout.Repository, prepared.GitCommonDirectory);
        Assert.Equal(_layout.Worktree, prepared.GitWorkTree);
        var caches = Path.Combine(_layout.Project, "caches");
        Assert.Equal(
        [
            ("rw", _layout.Worktree), ("ro", _layout.Repository),
            ("rw", Path.Combine(_layout.Repository, "objects")), ("rw", Path.Combine(_layout.Repository, "refs")),
            ("rw", Path.Combine(_layout.Repository, "logs")), ("rw", _layout.Administration),
            ("rw", Path.Combine(caches, "npm")), ("rw", Path.Combine(caches, "pnpm-store")), ("rw", Path.Combine(caches, "uv")),
            ("rw", Path.Combine(caches, "pip")), ("rw", Path.Combine(caches, "nuget")), ("rw", Path.Combine(caches, "ccache"))
        ], prepared.Policy!.Rules.Select(rule => (rule.WireClass, rule.Path)));
        Assert.All(prepared.Policy.Rules, rule => Assert.True(Directory.Exists(rule.Path), rule.Path));
        foreach (var directory in new[] { ".home", ".tmp", ".tools/bin", ".harness/plans", ".harness/exec-output", ".harness/exec-jobs" })
            Assert.True(Directory.Exists(Path.Combine(_layout.Worktree, directory)), directory);
        Assert.False(File.Exists(Path.Combine(_layout.Worktree, ".gitignore")));
        Assert.Contains(KeyValuePair.Create("npm_config_cache", Path.Combine(caches, "npm")), prepared.Policy.Environment);
        Assert.Contains(KeyValuePair.Create("npm_config_store_dir", Path.Combine(caches, "pnpm-store")), prepared.Policy.Environment);
        Assert.Contains(KeyValuePair.Create("UV_CACHE_DIR", Path.Combine(caches, "uv")), prepared.Policy.Environment);
        Assert.Contains(KeyValuePair.Create("UV_LINK_MODE", "hardlink"), prepared.Policy.Environment);
        Assert.Contains(KeyValuePair.Create("PIP_CACHE_DIR", Path.Combine(caches, "pip")), prepared.Policy.Environment);
        Assert.Contains(KeyValuePair.Create("NUGET_PACKAGES", Path.Combine(caches, "nuget")), prepared.Policy.Environment);
        Assert.Contains(KeyValuePair.Create("CCACHE_DIR", Path.Combine(caches, "ccache")), prepared.Policy.Environment);

        Directory.CreateDirectory(Path.Combine(_layout.Repository, "rr-cache"));
        Assert.Contains(ExecSandboxRoots.Prepare(_layout.Workspaces, _layout.Descriptor(CodingMode.Build)).Policy!.Rules,
            rule => rule == new ExecSandboxRule(Path.Combine(_layout.Repository, "rr-cache"), ExecSandboxAccess.ReadWrite));
    }

    [Fact]
    public void PlanPolicyKeepsTheWorktreeReadOnlyExceptItsRuntimeDirectories()
    {
        _layout.CreateGitLayout();
        var prepared = ExecSandboxRoots.Prepare(_layout.Workspaces, _layout.Descriptor(CodingMode.Plan));

        Assert.Equal(
        [
            ("rx", _layout.Worktree),
            ("rw", Path.Combine(_layout.Worktree, ".harness", "plans")),
            ("rw", Path.Combine(_layout.Worktree, ".harness", "exec-output")),
            ("rw", Path.Combine(_layout.Worktree, ".harness", "exec-jobs")),
            ("rw", Path.Combine(_layout.Worktree, ".home")),
            ("rw", Path.Combine(_layout.Worktree, ".tmp")),
            ("ro", _layout.Repository),
            ("ro", Path.Combine(_layout.Project, "caches"))
        ], prepared.Policy!.Rules.Select(rule => (rule.WireClass, rule.Path)));
        Assert.NotNull(ExecSandboxPolicy.ValidateScope(prepared.WorkingDirectory, prepared.Policy.Rules));
    }

    [Fact]
    public void PlanPreparationBreaksHardLinksFromWritableRuntimeDirectoriesToTrackedFiles()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Hard-link breaking uses statx link counts on Linux.");
        _layout.CreateGitLayout();
        var tracked = Path.Combine(_layout.Worktree, "main.c");
        File.WriteAllText(tracked, "original\n");
        Directory.CreateDirectory(Path.Combine(_layout.Worktree, ".home"));
        var planted = Path.Combine(_layout.Worktree, ".home", "link");
        // A hard link planted in Build mode, where both ends are writable.
        Assert.Equal(0, link(tracked, planted));

        ExecSandboxRoots.Prepare(_layout.Workspaces, _layout.Descriptor(CodingMode.Plan));

        // The writable copy is now a private inode: a plan-mode write to it cannot reach the
        // read-only tracked file, and its content was preserved.
        Assert.Equal("original\n", File.ReadAllText(planted));
        File.WriteAllText(planted, "evil\n");
        Assert.Equal("original\n", File.ReadAllText(tracked));
    }

    [Fact]
    public void PlanPreparationBreaksHardLinksHiddenByNameOrDirectoryModeAndKeepsPrograms()
    {
        if (!OperatingSystem.IsLinux()) return;
        _layout.CreateGitLayout();
        var tracked = Path.Combine(_layout.Worktree, "main.c");
        File.WriteAllText(tracked, "original\n");
        var home = Directory.CreateDirectory(Path.Combine(_layout.Worktree, ".home")).FullName;
        // Not UTF-8, so .NET cannot spell it; and one in a directory its owner closed to reading.
        byte[] unspellable = [.. System.Text.Encoding.UTF8.GetBytes(home + "/"), 0xFF, 0];
        Assert.Equal(0, link([.. System.Text.Encoding.UTF8.GetBytes(tracked), 0], unspellable));
        var closed = Directory.CreateDirectory(Path.Combine(home, "closed")).FullName;
        Assert.Equal(0, link(tracked, Path.Combine(closed, "link")));
        File.SetUnixFileMode(closed, UnixFileMode.None);
        // rustup installs its proxies as hard links of one program.
        var program = Path.Combine(home, "cargo");
        File.WriteAllText(program, "#!/bin/sh\n");
        const UnixFileMode executable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        File.SetUnixFileMode(program, executable);
        Assert.Equal(0, link(program, Path.Combine(home, "rustc")));

        ExecSandboxRoots.Prepare(_layout.Workspaces, _layout.Descriptor(CodingMode.Plan));

        using (var worktree = WorkspaceFileSystem.OpenExistingDirectoryChain(_layout.Worktree, []))
            Assert.Equal(1, worktree.Inspect("main.c").LinkCount);
        Assert.Equal("original\n", File.ReadAllText(Path.Combine(closed, "link")));
        Assert.Equal(executable, File.GetUnixFileMode(program));
        Assert.Equal(executable, File.GetUnixFileMode(Path.Combine(home, "rustc")));
        WorkspaceFileSystem.DeleteTreeAt(home); // The fixture's own cleanup cannot spell the first name either.
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int link(string existing, string created);

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int link(byte[] existing, byte[] created);

    [Fact]
    public void PreparationFailsClosedOnMissingOrLinkedLayout()
    {
        var descriptor = _layout.Descriptor(CodingMode.Plan);
        Assert.Throws<InvalidOperationException>(() => ExecSandboxRoots.Prepare(_layout.Workspaces, descriptor));
        Assert.False(Directory.Exists(_layout.Project), "A missing worktree must not be created by command preparation.");

        Directory.CreateDirectory(_layout.Worktree);
        Directory.CreateDirectory(Path.Combine(_layout.Repository, "objects"));
        Directory.CreateDirectory(Path.Combine(_layout.Repository, "refs"));
        Assert.Throws<InvalidOperationException>(() => ExecSandboxRoots.Prepare(_layout.Workspaces, descriptor));

        Directory.CreateDirectory(_layout.Administration);
        Directory.CreateDirectory(Path.Combine(_layout.Worktree, ".harness"));
        var outside = Path.Combine(_layout.Repository, "hooks");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(_layout.Worktree, ".harness", "plans"), outside);
        Assert.Contains("symbolic link", Assert.Throws<InvalidOperationException>(() =>
            ExecSandboxRoots.Prepare(_layout.Workspaces, descriptor)).Message);

        Directory.Delete(Path.Combine(_layout.Worktree, ".harness", "plans"));
        Assert.NotNull(ExecSandboxRoots.Prepare(_layout.Workspaces, descriptor).Policy);
        Assert.Throws<ArgumentException>(() => ExecSandboxRoots.Prepare(_layout.Workspaces,
            new ExecRootDescriptor("worktree", _layout.AgentId, _layout.ProjectId, _layout.ConversationId, "review")));
    }

    [Fact]
    public void ProjectSetupAndAgentRootsHaveTheirOwnShapes()
    {
        var setup = ExecSandboxRoots.Prepare(_layout.Workspaces, _layout.Setup);
        Assert.Equal(_layout.Project, setup.WorkingDirectory);
        Assert.True(Directory.Exists(_layout.Project));
        Assert.Equal([new ExecSandboxRule(_layout.Project, ExecSandboxAccess.ReadWrite)], setup.Policy!.Rules);
        Assert.Empty(setup.Policy.Environment);
        Assert.Equal(_layout.Repository, setup.GitDirectory);
        Assert.Null(setup.GitCommonDirectory);
        Assert.Null(setup.GitWorkTree);

        var agent = ExecSandboxRoots.Prepare(_layout.Workspaces, ExecRootDescriptor.Agent(TestWorkspaces.Owner, _layout.AgentId));
        Assert.Equal(Path.Combine(_layout.Root, _layout.AgentId.ToString("D")), agent.WorkingDirectory);
        Assert.Null(agent.Policy);
        Assert.Null(agent.GitDirectory);
    }

    [Fact]
    public void PolicyArgumentsRoundTripAndScopeIsBoundToTheWorkspaceProject()
    {
        var rules = new[]
        {
            new ExecSandboxRule(_layout.Worktree, ExecSandboxAccess.ReadExecute),
            new ExecSandboxRule(Path.Combine(_layout.Worktree, ".tmp"), ExecSandboxAccess.Temporary),
            new ExecSandboxRule(_layout.Repository, ExecSandboxAccess.ReadOnly),
            new ExecSandboxRule(_layout.Project, ExecSandboxAccess.ReadWrite)
        };
        var arguments = new Collection<string> { "before" };
        new ExecSandboxPolicy(rules, []).AppendArguments(arguments);
        arguments.Add(_layout.Worktree);
        Assert.Equal(["before", "--policy", "4", "rx", _layout.Worktree, "tmp", Path.Combine(_layout.Worktree, ".tmp"),
            "ro", _layout.Repository, "rw", _layout.Project, _layout.Worktree], arguments);
        Assert.True(ExecSandboxPolicy.TryParseArguments(arguments, 1, out var parsed, out var next));
        Assert.Equal(rules, parsed);
        Assert.Equal(arguments.Count - 1, next);

        foreach (var invalid in new[] { ["--policy"], ["--policy", "0"], ["--policy", "01", "rw", "/x"], ["--policy", "1", "rwx", "/x"],
                     ["--policy", "2", "rw", "/x"], ["--policy", "33"], new[] { "--other", "1", "rw", "/x" } })
            Assert.False(ExecSandboxPolicy.TryParseArguments(invalid, 0, out _, out _), string.Join(' ', invalid));
        Assert.Throws<InvalidOperationException>(() => new ExecSandboxPolicy([], []).AppendArguments([]));
        var offline = new Collection<string>();
        new ExecSandboxPolicy([rules[0]], [], DenyNetwork: true).AppendArguments(offline);
        Assert.Equal(["--no-network", "--policy", "1", "rx", _layout.Worktree], offline);

        Assert.Equal(_layout.Project, ExecSandboxPolicy.ValidateScope(_layout.Worktree, rules));
        Assert.Equal(_layout.Project, ExecSandboxPolicy.ValidateScope(_layout.Project, rules));
        var otherProject = Path.Combine(_layout.Root, "projects", Guid.NewGuid().ToString("D"));
        foreach (var rule in new[]
                 {
                     new ExecSandboxRule(otherProject, ExecSandboxAccess.ReadOnly),
                     new ExecSandboxRule(Path.Combine(_layout.Root, _layout.AgentId.ToString("D")), ExecSandboxAccess.ReadOnly),
                     new ExecSandboxRule(_layout.Project + "-sibling", ExecSandboxAccess.ReadOnly),
                     new ExecSandboxRule(_layout.Worktree + "/../../../" + Path.GetFileName(otherProject), ExecSandboxAccess.ReadOnly),
                     new ExecSandboxRule(_layout.Worktree + "/", ExecSandboxAccess.ReadOnly),
                     new ExecSandboxRule("relative/path", ExecSandboxAccess.ReadOnly),
                     new ExecSandboxRule("/etc", ExecSandboxAccess.ReadOnly)
                 })
            Assert.Null(ExecSandboxPolicy.ValidateScope(_layout.Worktree, [rule]));
        Assert.Null(ExecSandboxPolicy.ValidateScope(_layout.Worktree, [rules[0], rules[0]]));
        Assert.Null(ExecSandboxPolicy.ValidateScope(Path.Combine(_layout.Root, _layout.AgentId.ToString("D")), rules));
        Assert.Null(ExecSandboxPolicy.ValidateScope(Path.Combine(_layout.Project, "worktrees"), rules));
    }

    [Fact]
    public async Task ManagedSandboxAppliesBuildEnvironmentAndCaches()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Managed sandbox execution is a Linux Landlock contract.");
        _layout.CreateGitLayout();
        var prepared = ExecSandboxRoots.Prepare(_layout.Workspaces, _layout.Descriptor(CodingMode.Build));
        var result = await ExecTool.ExecuteAsync(
            "set -e; touch built; printf '%s|%s|%s|%s' \"$HOME\" \"$TMPDIR\" \"$npm_config_cache\" \"${PATH%%:*}\"; touch \"$CCACHE_DIR/entry\"",
            prepared.WorkingDirectory, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken,
            policy: prepared.Policy);

        Assert.True(result.Status == "succeeded", result.Stderr + result.Error);
        Assert.Equal($"{_layout.Worktree}/.home|{_layout.Worktree}/.tmp|{_layout.Project}/caches/npm|{_layout.Worktree}/.tools/bin",
            result.Stdout);
        Assert.True(File.Exists(Path.Combine(_layout.Worktree, "built")));
        Assert.True(File.Exists(Path.Combine(_layout.Project, "caches", "ccache", "entry")));
    }

    [Fact]
    public async Task ProgramStartPassesEachArgumentSeparatelyBeyondTheSingleStringBound()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Managed sandbox execution is a Linux Landlock contract.");
        _layout.CreateGitLayout();
        var prepared = ExecSandboxRoots.Prepare(_layout.Workspaces, _layout.Descriptor(CodingMode.Build));
        // 6,000 file arguments (about 240 KB): as one shell command string this exceeds the
        // kernel's 128 KiB bound per argv string (E2BIG); as separate strings it does not.
        var files = Enumerable.Range(0, 6000).Select(index => $"./src/components/feature/file{index:D5}.tsx").ToArray();
        var info = ExecSandbox.BuildProgramStartInfo(prepared.WorkingDirectory,
            ["/bin/sh", "-c", "printf '%s|%s' \"$#\" \"$1\"", "sh", .. files], useTrustedLauncher: false, prepared.Policy);
        info.RedirectStandardInput = false;
        using var process = System.Diagnostics.Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);
        Assert.Equal("6000|./src/components/feature/file00000.tsx", output);
        Assert.Throws<ArgumentException>(() => ExecSandbox.BuildProgramStartInfo(prepared.WorkingDirectory, ["sh"], false));
    }

    [Fact]
    public async Task ManagedSandboxDeniesTcpOnlyWhenThePolicyDeniesNetwork()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux() || Environment.OSVersion.Version < new Version(6, 7),
            "Landlock TCP restriction needs Linux 6.7 (ABI 4).");
        _layout.CreateGitLayout();
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var prepared = ExecSandboxRoots.Prepare(_layout.Workspaces, _layout.Descriptor(CodingMode.Build));
        var connect = $"exec 3<>/dev/tcp/127.0.0.1/{port}";
        var open = await ExecTool.ExecuteAsync(connect, prepared.WorkingDirectory, TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken, policy: prepared.Policy);
        Assert.True(open.Status == "succeeded", open.Stderr + open.Error);
        var denied = await ExecTool.ExecuteAsync(connect, prepared.WorkingDirectory, TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken, policy: prepared.Policy! with { DenyNetwork = true });
        Assert.Equal("failed", denied.Status);
        Assert.Contains("Permission denied", denied.Stderr);
    }

    [Fact]
    public async Task ManagedSandboxEnforcesPlanModeAndProjectIsolation()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Managed sandbox execution is a Linux Landlock contract.");
        var parent = ProjectLayoutFixture.ConfinementParent();
        Assert.SkipWhen(parent is null, "Confinement fixtures need a checkout outside /tmp and /dev/shm.");
        using var layout = new ProjectLayoutFixture(parent);
        layout.CreateGitLayout();
        await File.WriteAllTextAsync(Path.Combine(layout.Worktree, "source.txt"), "original", TestContext.Current.CancellationToken);
        var otherProject = Path.Combine(layout.Root, "projects", Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(otherProject);
        await File.WriteAllTextAsync(Path.Combine(otherProject, "secret"), "other", TestContext.Current.CancellationToken);
        var otherAgent = Path.Combine(layout.Root, Guid.NewGuid().ToString("D"));
        Directory.CreateDirectory(otherAgent);

        var plan = ExecSandboxRoots.Prepare(layout.Workspaces, layout.Descriptor(CodingMode.Plan));
        var script = string.Join('\n',
            "status=0",
            "cat source.txt >/dev/null || status=11",
            "if printf x > source.txt 2>/dev/null; then status=12; fi",
            "if touch created 2>/dev/null; then status=13; fi",
            "printf plan > .harness/plans/plan.md || status=14",
            "touch .home/h .tmp/t .harness/exec-output/o .harness/exec-jobs/j || status=15",
            $"if touch '{layout.Repository}/objects/x' 2>/dev/null; then status=16; fi",
            $"if cat '{otherProject}/secret' 2>/dev/null; then status=17; fi",
            $"if ls '{otherAgent}' >/dev/null 2>&1; then status=18; fi",
            $"if touch '{layout.Project}/caches/npm/x' 2>/dev/null; then status=19; fi",
            "exit $status");
        var result = await ExecTool.ExecuteAsync(script, plan.WorkingDirectory, TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken, policy: plan.Policy);
        Assert.True(result.Status == "succeeded", $"exit {result.ExitCode}: {result.Stderr}{result.Error}");
        Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(layout.Worktree, "source.txt"), TestContext.Current.CancellationToken));
        Assert.Equal("plan", await File.ReadAllTextAsync(Path.Combine(layout.Worktree, ".harness", "plans", "plan.md"), TestContext.Current.CancellationToken));

        var build = ExecSandboxRoots.Prepare(layout.Workspaces, layout.Descriptor(CodingMode.Build));
        var built = await ExecTool.ExecuteAsync(string.Join('\n',
                "printf changed > source.txt",
                $"touch '{layout.Repository}/objects/x'",
                $"if touch '{layout.Repository}/config' 2>/dev/null; then exit 21; fi",
                $"if cat '{otherProject}/secret' 2>/dev/null; then exit 22; fi"),
            build.WorkingDirectory, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken, policy: build.Policy);
        Assert.True(built.Status == "succeeded", $"exit {built.ExitCode}: {built.Stderr}{built.Error}");
        Assert.Equal("changed", await File.ReadAllTextAsync(Path.Combine(layout.Worktree, "source.txt"), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(Path.Combine(layout.Repository, "config")));

        // The managed fallback re-validates a tampered policy before confinement.
        var outside = new ExecSandboxPolicy([new(otherProject, ExecSandboxAccess.ReadWrite)], []);
        var refused = await ExecTool.ExecuteAsync("touch escaped", layout.Worktree, TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken, policy: outside);
        Assert.Equal("failed", refused.Status);
        Assert.Contains("outside its project scope", refused.Stderr);
        Assert.False(File.Exists(Path.Combine(layout.Worktree, "escaped")));
        var link = Path.Combine(layout.Worktree, "linked-objects");
        Directory.CreateSymbolicLink(link, Path.Combine(layout.Repository, "objects"));
        var linked = await ExecTool.ExecuteAsync("true", layout.Worktree, TimeSpan.FromSeconds(30),
            TestContext.Current.CancellationToken, policy: new([new(link, ExecSandboxAccess.ReadWrite)], []));
        Assert.Equal("failed", linked.Status);
        Assert.Contains("traverses a link", linked.Stderr);
    }
}
