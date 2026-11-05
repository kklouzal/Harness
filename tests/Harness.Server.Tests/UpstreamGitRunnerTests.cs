using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Harness.Server.Tests;

public sealed class UpstreamGitRunnerTests : IAsyncLifetime
{
    private const string Token = "github_pat_fixture_0123456789abcdefABCDEF";
    private static readonly GitHubRepository Remote = new("octo", "widgets");
    private ProjectLayoutFixture _layout = null!;
    private GitHttpFixture _server = null!;
    private UpstreamGitRunner _runner = null!;
    private string _upstream = null!;
    private string _seed = null!;

    public async ValueTask InitializeAsync()
    {
        // Under the checkout (not /tmp) so Landlock denials are observable.
        _layout = new ProjectLayoutFixture(ProjectLayoutFixture.ConfinementParent());
        FixtureGit.InitBare(_layout.Repository);
        _server = await GitHttpFixture.StartAsync(Path.Combine(_layout.Root, "github"), Token);
        _upstream = _server.Repository(Remote.Owner, Remote.Name);
        FixtureGit.InitBare(_upstream);
        _seed = FixtureGit.Commit(_upstream, null, "seed", "seed");
        FixtureGit.Run(_upstream, "update-ref", "refs/heads/main", _seed);
        _runner = new UpstreamGitRunner(_layout.Settings, UpstreamEndpoints.Loopback(_server.BaseAddress, _server.BaseAddress));
    }

    public async ValueTask DisposeAsync()
    {
        await _server.DisposeAsync();
        _layout.Dispose();
    }

    private static bool Supported => OperatingSystem.IsLinux() && File.Exists(ExecSandbox.GitExecutable);

    [Fact]
    public async Task FetchMirrorsTheDefaultBranchAndOnlyFastForwardsLocalMain()
    {
        Assert.SkipWhen(!Supported, "Network git needs Linux Landlock and /usr/bin/git.");
        var token = TestContext.Current.CancellationToken;
        var config = File.ReadAllText(Path.Combine(_layout.Repository, "config"));
        var repository = _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId);

        var first = await _runner.FetchDefaultBranchAsync(repository, Remote, Token, "main", "main", UpstreamGitRunner.FetchTimeout, token);
        Assert.All(first, item => Assert.Equal('*', item.Flag));
        Assert.Equal(_seed, FixtureGit.Ref(_layout.Repository, "refs/remotes/upstream/main"));
        Assert.Equal(_seed, FixtureGit.Ref(_layout.Repository, "refs/heads/main"));

        var again = await _runner.FetchDefaultBranchAsync(repository, Remote, Token, "main", "main", UpstreamGitRunner.FetchTimeout, token);
        Assert.All(again, item => Assert.Equal('=', item.Flag));

        var second = FixtureGit.Commit(_upstream, _seed, "two", "two");
        FixtureGit.Run(_upstream, "update-ref", "refs/heads/main", second);
        var forward = await _runner.FetchDefaultBranchAsync(repository, Remote, Token, "main", "main", UpstreamGitRunner.FetchTimeout, token);
        Assert.All(forward, item => Assert.Equal(' ', item.Flag));
        Assert.Equal(second, FixtureGit.Ref(_layout.Repository, "refs/heads/main"));

        // Something outside Harness committed to local main: git refuses the non-fast-forward.
        var local = FixtureGit.Commit(_layout.Repository, second, "local", "local");
        FixtureGit.Run(_layout.Repository, "update-ref", "refs/heads/main", local);
        var third = FixtureGit.Commit(_upstream, second, "three", "three");
        FixtureGit.Run(_upstream, "update-ref", "refs/heads/main", third);
        // A dry run (the upstream save check) reports the same refusal and moves no ref.
        var dry = await _runner.FetchDefaultBranchAsync(repository, Remote, Token, "main", "main", UpstreamGitRunner.FetchTimeout, token,
            dryRun: true);
        Assert.True(Assert.Single(dry, item => item.LocalRef == "refs/heads/main").Rejected);
        Assert.Equal(third, Assert.Single(dry, item => item.LocalRef == "refs/remotes/upstream/main").NewCommit);
        Assert.Equal(local, FixtureGit.Ref(_layout.Repository, "refs/heads/main"));
        Assert.Equal(second, FixtureGit.Ref(_layout.Repository, "refs/remotes/upstream/main"));
        var diverged = await _runner.FetchDefaultBranchAsync(repository, Remote, Token, "main", "main", UpstreamGitRunner.FetchTimeout, token);
        var main = Assert.Single(diverged, item => item.LocalRef == "refs/heads/main");
        Assert.True(main.Rejected, string.Join("; ", diverged));
        Assert.Equal(local, main.OldCommit);
        Assert.Equal(local, FixtureGit.Ref(_layout.Repository, "refs/heads/main"));
        Assert.Equal(third, FixtureGit.Ref(_layout.Repository, "refs/remotes/upstream/main"));

        // Nothing was written to the repository configuration and no FETCH_HEAD was left.
        Assert.Equal(config, File.ReadAllText(Path.Combine(_layout.Repository, "config")));
        Assert.False(File.Exists(Path.Combine(_layout.Repository, "FETCH_HEAD")));
        var expected = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("x-access-token:" + Token));
        Assert.All(_server.AuthorizationHeaders, header => Assert.Equal(expected, header));
    }

    [Fact]
    public async Task PushIsFastForwardOnlyUnlessLeasedOnTheExactRemoteCommit()
    {
        Assert.SkipWhen(!Supported, "Network git needs Linux Landlock and /usr/bin/git.");
        var token = TestContext.Current.CancellationToken;
        var repository = _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId);
        await _runner.FetchDefaultBranchAsync(repository, Remote, Token, "main", "main", UpstreamGitRunner.FetchTimeout, token);
        var one = FixtureGit.Commit(_layout.Repository, _seed, "one", "one");
        var two = FixtureGit.Commit(_layout.Repository, one, "two", "two");
        var rewrite = FixtureGit.Commit(_layout.Repository, _seed, "rewrite", "rewrite");
        const string branch = "harness/demo/conversation";

        Assert.Equal(UpstreamPushOutcome.Created, (await _runner.PushAsync(repository, Remote, Token, one, branch, null, token)).Outcome);
        Assert.Equal(UpstreamPushOutcome.UpToDate, (await _runner.PushAsync(repository, Remote, Token, one, branch, null, token)).Outcome);
        // An exact retry after an unrecorded push stays idempotent even with a stale lease.
        Assert.Equal(UpstreamPushOutcome.UpToDate, (await _runner.PushAsync(repository, Remote, Token, one, branch, "", token)).Outcome);
        Assert.Equal(UpstreamPushOutcome.FastForwarded, (await _runner.PushAsync(repository, Remote, Token, two, branch, null, token)).Outcome);
        Assert.Equal(UpstreamPushOutcome.RejectedNonFastForward,
            (await _runner.PushAsync(repository, Remote, Token, rewrite, branch, null, token)).Outcome);
        Assert.Equal(UpstreamPushOutcome.RejectedStale,
            (await _runner.PushAsync(repository, Remote, Token, rewrite, branch, one, token)).Outcome);
        Assert.Equal(two, FixtureGit.Ref(_upstream, "refs/heads/" + branch));
        Assert.Equal(UpstreamPushOutcome.Forced, (await _runner.PushAsync(repository, Remote, Token, rewrite, branch, two, token)).Outcome);
        Assert.Equal(rewrite, FixtureGit.Ref(_upstream, "refs/heads/" + branch));
        // The upstream default branch is untouched by every push.
        Assert.Equal(_seed, FixtureGit.Ref(_upstream, "refs/heads/main"));
    }

    [Fact]
    public async Task FailuresAreActionableAndNeverEchoTheToken()
    {
        Assert.SkipWhen(!Supported, "Network git needs Linux Landlock and /usr/bin/git.");
        var token = TestContext.Current.CancellationToken;
        var repository = _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId);

        var rejected = await Assert.ThrowsAsync<UpstreamException>(() =>
            _runner.FetchDefaultBranchAsync(repository, Remote, "github_pat_wrong", "main", "main", UpstreamGitRunner.FetchTimeout, token));
        Assert.Equal("credentials_rejected", rejected.Code);
        var anonymous = await Assert.ThrowsAsync<UpstreamException>(() =>
            _runner.FetchDefaultBranchAsync(repository, Remote, null, "main", "main", UpstreamGitRunner.FetchTimeout, token));
        Assert.Equal("credentials_rejected", anonymous.Code);
        Assert.Contains(null, _server.AuthorizationHeaders);

        var missing = await Assert.ThrowsAsync<UpstreamException>(() =>
            _runner.FetchDefaultBranchAsync(repository, Remote, Token, "absent", "main", UpstreamGitRunner.FetchTimeout, token));
        Assert.Equal("remote_ref_missing", missing.Code);
        var unknown = await Assert.ThrowsAsync<UpstreamException>(() =>
            _runner.FetchDefaultBranchAsync(repository, new("octo", "missing"), Token, "main", "main", UpstreamGitRunner.FetchTimeout, token));
        Assert.Equal("repository_not_found", unknown.Code);
        foreach (var failure in new[] { rejected, anonymous, missing, unknown })
            Assert.DoesNotContain(Token, failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheTokenTravelsOnlyAsAHostScopedHeaderInAFreshEnvironment()
    {
        var repository = new UpstreamRepository(TestWorkspaces.Owner, Guid.NewGuid(), "/srv/projects/p", "/srv/projects/p/repo.git");
        var start = _runner.StartInfo(repository, ["push", "--porcelain", "https://example.invalid/x.git", "a:b"], Token);
        Assert.DoesNotContain(start.ArgumentList, argument => argument.Contains(Token, StringComparison.Ordinal)
            || argument.Contains("extraHeader", StringComparison.OrdinalIgnoreCase));
        var arguments = start.ArgumentList.ToList();
        var git = arguments.IndexOf(ExecSandbox.GitExecutable);
        Assert.True(git > 0);
        // Managed Landlock sandbox: the project is the root, repo.git the only writable rule.
        Assert.Equal(["--policy", "1", "rw", repository.GitDirectory, repository.ProjectDirectory],
            arguments[(arguments.IndexOf(ExecSandbox.InvocationArgument) + 1)..(arguments.IndexOf(ExecSandbox.InvocationArgument) + 6)]);
        var configuration = arguments[(git + 1)..arguments.IndexOf("push")];
        foreach (var setting in new[] { "core.hooksPath=/dev/null", "protocol.allow=never", "protocol.http.allow=always",
                     "credential.helper=", "http.followRedirects=false", "gc.auto=0", "maintenance.auto=false" })
            Assert.Contains(setting, configuration);
        // The sidecar runner's isolated base (no time zone) plus the repository and the credential.
        Assert.Equal(new[] { "GIT_ATTR_NOSYSTEM", "GIT_CONFIG_COUNT", "GIT_CONFIG_GLOBAL", "GIT_CONFIG_KEY_0", "GIT_CONFIG_NOSYSTEM",
                "GIT_CONFIG_VALUE_0", "GIT_DIR", "GIT_EDITOR", "GIT_NO_REPLACE_OBJECTS", "GIT_OPTIONAL_LOCKS", "GIT_PAGER",
                "GIT_SEQUENCE_EDITOR", "GIT_TERMINAL_PROMPT", "HOME", "LANG", "LC_ALL", "PAGER", "PATH", "XDG_CONFIG_HOME" },
            start.Environment.Keys.Order(StringComparer.Ordinal));
        Assert.Equal($"http.{_server.BaseAddress.GetLeftPart(UriPartial.Authority)}/.extraHeader", start.Environment["GIT_CONFIG_KEY_0"]);
        Assert.Equal("Authorization: Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("x-access-token:" + Token)),
            start.Environment["GIT_CONFIG_VALUE_0"]);
        Assert.Equal(repository.GitDirectory, start.Environment["GIT_DIR"]);
        Assert.Equal("/dev/null", start.Environment["GIT_CONFIG_GLOBAL"]);

        var anonymous = _runner.StartInfo(repository, ["ls-remote", "https://example.invalid/x.git"], null);
        Assert.False(anonymous.Environment.ContainsKey("GIT_CONFIG_COUNT"));

        // Production allows HTTPS to github.com only.
        var production = new UpstreamGitRunner(_layout.Settings, UpstreamEndpoints.GitHub);
        var productionArguments = production.StartInfo(repository, ["fetch"], Token).ArgumentList.ToList();
        Assert.Contains("protocol.https.allow=always", productionArguments);
        Assert.DoesNotContain("protocol.http.allow=always", productionArguments);
        Assert.Equal("http.https://github.com/.extraHeader", production.StartInfo(repository, ["fetch"], Token).Environment["GIT_CONFIG_KEY_0"]);
        Assert.Equal("https://github.com/octo/widgets.git", UpstreamEndpoints.GitHub.GitUrl(Remote));
        Assert.Throws<ArgumentException>(() => UpstreamEndpoints.Loopback(new Uri("http://example.com/"), new Uri("http://127.0.0.1/")));
        Assert.Throws<ArgumentException>(() => UpstreamEndpoints.Loopback(new Uri("http://127.0.0.1/x/"), new Uri("http://127.0.0.1/")));
    }

    [Fact]
    public void AlternatesAndLinkedRepositoryLayoutsAreRefusedBeforeAnyNetworkRun()
    {
        var information = Path.Combine(_layout.Repository, "objects", "info");
        Directory.CreateDirectory(information);
        _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId);
        foreach (var name in new[] { "alternates", "http-alternates" })
        {
            var path = Path.Combine(information, name);
            File.WriteAllText(path, "/elsewhere/objects\n");
            Assert.Equal("repository_alternates", Assert.Throws<UpstreamException>(() => _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId)).Code);
            File.Delete(path);
            File.CreateSymbolicLink(path, "/nonexistent/target");
            Assert.Equal("repository_alternates", Assert.Throws<UpstreamException>(() => _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId)).Code);
            File.Delete(path);
        }
        Directory.Delete(information);
        Directory.CreateSymbolicLink(information, Path.Combine(_layout.Root, "github"));
        Assert.Equal("repository_unavailable", Assert.Throws<UpstreamException>(() => _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId)).Code);
        Directory.Delete(information);
        Assert.Equal("repository_unavailable", Assert.Throws<UpstreamException>(() => _runner.OpenRepository(TestWorkspaces.Owner, Guid.NewGuid())).Code);
    }

    [Fact]
    public async Task TheSandboxKeepsGitInsideTheProjectRepositoryEvenWithAPlantedAlternate()
    {
        Assert.SkipWhen(!Supported, "Network git needs Linux Landlock and /usr/bin/git.");
        Assert.SkipWhen(ProjectLayoutFixture.ConfinementParent() is null, "Confinement fixtures need a checkout outside /tmp and /dev/shm.");
        // Another project's objects, outside this project's directory.
        var foreign = Path.Combine(_layout.Root, "projects", Guid.NewGuid().ToString("D"), "repo.git");
        FixtureGit.InitBare(foreign);
        var secret = FixtureGit.Run(foreign, Encoding.UTF8.GetBytes("other project's data"), "hash-object", "-w", "--stdin");
        var repository = _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId);
        // Planted after the refusal check (the race the sandbox closes).
        var information = Path.Combine(_layout.Repository, "objects", "info");
        Directory.CreateDirectory(information);
        File.WriteAllText(Path.Combine(information, "alternates"), Path.Combine(foreign, "objects") + "\n");
        Assert.Equal("other project's data", FixtureGit.Run(_layout.Repository, "cat-file", "blob", secret));

        using var owner = new FileProcessOwner();
        var process = new Process { EnableRaisingEvents = true };
        owner.Prepare(process, trusted: false);
        process.StartInfo = _runner.StartInfo(repository, ["cat-file", "blob", secret], Token);
        var result = await GitRunner.RunPreparedAsync(process, owner, null, 30, false, TestContext.Current.CancellationToken);
        Assert.Equal("failed", result.Status);
        Assert.DoesNotContain("other project's data", Encoding.UTF8.GetString(result.Stdout), StringComparison.Ordinal);
        Assert.True(result.ProcessSettlementConfirmed);
    }

    // With redirects disabled git reports a redirect only as curl's "returned error: 30x"; stderr
    // also quotes the URL, so a repository whose name contains "redirect" or "ssl" is not misread.
    [Theory]
    [InlineData("widgets", 301, "repository_moved")]
    [InlineData("widgets", 308, "repository_moved")]
    [InlineData("redirector-ssl", 503, "network_unavailable")]
    public async Task FailuresAreClassifiedByGitsMessagesNotByTheQuotedUrl(string name, int status, string code)
    {
        Assert.SkipWhen(!Supported, "Network git needs Linux Landlock and /usr/bin/git.");
        _server.Intercept = context =>
        {
            context.Response.StatusCode = status;
            if (status / 100 == 3) context.Response.Headers.Location = "/octo/elsewhere.git/info/refs?service=git-upload-pack";
            return Task.FromResult(true);
        };
        var repository = _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId);
        var failure = await Assert.ThrowsAsync<UpstreamException>(() => _runner.FetchDefaultBranchAsync(repository,
            new GitHubRepository("octo", name), Token, "main", "main", UpstreamGitRunner.FetchTimeout, TestContext.Current.CancellationToken));
        Assert.Equal(code, failure.Code);
    }

    [Fact]
    public async Task CancellationStopsAStalledTransfer()
    {
        Assert.SkipWhen(!Supported, "Network git needs Linux Landlock and /usr/bin/git.");
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server.Intercept = async context =>
        {
            stalled.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, context.RequestAborted); }
            catch (OperationCanceledException) { }
            return true;
        };
        var repository = _runner.OpenRepository(TestWorkspaces.Owner, _layout.ProjectId);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var fetch = _runner.FetchDefaultBranchAsync(repository, Remote, Token, "main", "main", UpstreamGitRunner.FetchTimeout, cancellation.Token);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var watch = Stopwatch.StartNew();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetch);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
        Assert.Null(FixtureGit.Ref(_layout.Repository, "refs/heads/main"));
    }
}
