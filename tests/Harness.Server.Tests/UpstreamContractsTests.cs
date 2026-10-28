using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class UpstreamContractsTests
{
    [Theory]
    [InlineData("https://github.com/octo/widgets", "octo", "widgets")]
    [InlineData("https://github.com/octo/widgets.git", "octo", "widgets")]
    [InlineData("https://GitHub.com/Octo-Org/my.repo_name-2", "Octo-Org", "my.repo_name-2")]
    public void GitHubUrlsAreParsedStrictly(string url, string owner, string name)
    {
        Assert.True(GitHubRepository.TryParse(url, out var repository, out var error));
        Assert.Null(error);
        Assert.Equal(new GitHubRepository(owner, name), repository);
        Assert.Equal($"https://github.com/{owner}/{name}", repository!.WebUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://github.com/octo/widgets")]
    [InlineData("git@github.com:octo/widgets.git")]
    [InlineData("ssh://git@github.com/octo/widgets.git")]
    [InlineData("file:///srv/repo.git")]
    [InlineData("https://gitlab.com/octo/widgets")]
    [InlineData("https://github.com.evil.example/octo/widgets")]
    [InlineData("https://github.com:443/octo/widgets")]
    [InlineData("https://user:token@github.com/octo/widgets")]
    [InlineData("https://github.com/octo/widgets/")]
    [InlineData("https://github.com/octo/widgets/tree/main")]
    [InlineData("https://github.com/octo/widgets?x=1")]
    [InlineData("https://github.com/octo/widgets#readme")]
    [InlineData("https://github.com/octo")]
    [InlineData("https://github.com//widgets")]
    [InlineData("https://github.com/-octo/widgets")]
    [InlineData("https://github.com/oc--to/widgets")]
    [InlineData("https://github.com/octo/..")]
    [InlineData("https://github.com/octo/.git")]
    [InlineData("https://github.com/octo/wid gets")]
    [InlineData(" https://github.com/octo/widgets")]
    [InlineData("https://github.com/octo/widgets\n")]
    [InlineData("https://github.com/octo/widgets.git.git")]
    [InlineData("https://github.com/octo/%2e%2e")]
    public void EverythingElseIsRefused(string? url)
    {
        Assert.False(GitHubRepository.TryParse(url, out var repository, out var error));
        Assert.Null(repository);
        Assert.Contains("https://github.com/OWNER/REPOSITORY", error, StringComparison.Ordinal);
    }

    [Fact]
    public void BranchNamesPrefixesAndSlugsFollowTheStrictSubset()
    {
        foreach (var valid in new[] { "main", "release/2.0", "feature_x-1" }) Assert.True(UpstreamRefNames.IsBranch(valid), valid);
        foreach (var invalid in new[] { "", "a..b", ".hidden", "a/.b", "x.lock", "a//b", "/a", "a/", "a b", "a~1", "a^", "a:b", "HEAD", "a\\b",
                     new string('a', UpstreamRefNames.MaximumBranchLength + 1) })
            Assert.False(UpstreamRefNames.IsBranch(invalid), invalid);
        Assert.True(UpstreamRefNames.IsPrefix("harness/demo/"));
        Assert.False(UpstreamRefNames.IsPrefix("harness/demo"));
        Assert.False(UpstreamRefNames.IsPrefix("/"));
        Assert.False(UpstreamRefNames.IsPrefix("harness//"));
        Assert.True(UpstreamRefNames.IsSlug("fix-login-2"));
        Assert.False(UpstreamRefNames.IsSlug("-x"));
        Assert.False(UpstreamRefNames.IsSlug("Fix"));
        Assert.True(UpstreamRefNames.PrefixCovers("release/", "release/main"));
        Assert.True(UpstreamRefNames.PrefixCovers("main/", "main"));
        Assert.False(UpstreamRefNames.PrefixCovers("harness/demo/", "main"));
        Assert.Equal("harness/cafe-o-lait-v2/", UpstreamRefNames.DefaultPrefix(Guid.NewGuid(), "Café  au-lait  v2!".Replace("au", "o")));
        var id = Guid.NewGuid();
        Assert.Equal($"harness/project-{id.ToString("N")[..8]}/", UpstreamRefNames.DefaultPrefix(id, "日本語"));
        Assert.True(UpstreamRefNames.IsPrefix(UpstreamRefNames.DefaultPrefix(id, new string('x', 500))));
    }

    [Fact]
    public void CredentialsAreBoundToTheirProjectAndKey()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var protector = new UpstreamCredentialProtector(key);
        var project = Guid.NewGuid();
        const string token = "github_pat_11AAAA_bbbbCCCCddddEEEE";
        var ciphertext = protector.Protect(project, token);
        Assert.DoesNotContain(System.Text.Encoding.ASCII.GetBytes(token), new[] { ciphertext });
        Assert.Equal(-1, ciphertext.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes("github_pat")));
        Assert.Equal(token, protector.Unprotect(project, ciphertext));
        Assert.NotEqual(ciphertext, protector.Protect(project, token));
        Assert.True(ciphertext.Length <= UpstreamCredentialProtector.MaximumCiphertextBytes);
        Assert.True(protector.IsCurrentKey(ciphertext));

        Assert.Equal("credential_unreadable", Assert.Throws<UpstreamException>(() => protector.Unprotect(Guid.NewGuid(), ciphertext)).Code);
        var tampered = ciphertext.ToArray();
        tampered[^1] ^= 1;
        Assert.Equal("credential_unreadable", Assert.Throws<UpstreamException>(() => protector.Unprotect(project, tampered)).Code);
        var other = new UpstreamCredentialProtector(RandomNumberGenerator.GetBytes(32));
        Assert.Equal("credential_key_changed", Assert.Throws<UpstreamException>(() => other.Unprotect(project, ciphertext)).Code);
        Assert.False(other.IsCurrentKey(ciphertext));

        Assert.True(UpstreamCredentialProtector.ValidToken("ghp_abc"));
        foreach (var invalid in new[] { null, "", "has space", "tab\t", "é", new string('a', 256) })
            Assert.False(UpstreamCredentialProtector.ValidToken(invalid));
        Assert.Throws<ArgumentException>(() => protector.Protect(project, "has space"));
        Assert.DoesNotContain(token, new UpstreamSettingsUpdate(1, "https://github.com/o/r", null, null, true, null, "replace", token).ToString());
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public void TheKeyFileIsOperatorProvisionedPrivateAndOutsideAgentReach()
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "The key file's permission check is Unix-specific.");
        var root = Path.Combine(Path.GetTempPath(), "harness-upstream-key-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            UpstreamCredentialProtector Protector(string? path) => new(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    [UpstreamCredentialProtector.KeyPathSetting] = path,
                    ["Workspaces:RootPath"] = Path.Combine(root, "workspaces"),
                    ["ExecutionRuntime:TokenPath"] = Path.Combine(root, "control", "token")
                }).Build());
            var project = Guid.NewGuid();

            var unconfigured = Protector(null);
            Assert.False(unconfigured.Available);
            Assert.Equal("credential_storage_unavailable", Assert.Throws<UpstreamException>(() => unconfigured.Protect(project, "ghp_x")).Code);
            Assert.Throws<InvalidOperationException>(() => Protector(Path.Combine(root, "workspaces", "agent", "key")));
            Assert.Throws<InvalidOperationException>(() => Protector(Path.Combine(root, "control", "key")));
            Assert.Throws<InvalidOperationException>(() => Protector("relative/key"));

            var keyPath = Path.Combine(root, "key");
            // A configured path whose file is absent (the optional Kubernetes Secret) is not
            // available, and becomes available once the file exists, without a new instance.
            var pending = Protector(keyPath);
            Assert.False(pending.Available);
            Assert.Equal("credential_storage_unavailable", Assert.Throws<UpstreamException>(pending.RequireAvailable).Code);
            File.WriteAllText(keyPath, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "\n");
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            // Kubernetes Secret files are symlinks into the projected volume.
            var linked = Path.Combine(root, "linked-key");
            File.CreateSymbolicLink(linked, keyPath);
            Assert.True(pending.Available);
            var ciphertext = Protector(keyPath).Protect(project, "ghp_x");
            Assert.Equal("ghp_x", Protector(linked).Unprotect(project, ciphertext));

            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.OtherRead);
            Assert.Equal("credential_storage_unavailable", Assert.Throws<UpstreamException>(() => Protector(keyPath).Protect(project, "ghp_x")).Code);
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.WriteAllText(keyPath, Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)));
            Assert.Equal("credential_storage_unavailable", Assert.Throws<UpstreamException>(() => Protector(keyPath).Protect(project, "ghp_x")).Code);
            File.WriteAllText(keyPath, "not base64!");
            Assert.Equal("credential_storage_unavailable", Assert.Throws<UpstreamException>(() => Protector(keyPath).Protect(project, "ghp_x")).Code);
            Assert.Equal("credential_storage_unavailable",
                Assert.Throws<UpstreamException>(() => Protector(Path.Combine(root, "missing")).Protect(project, "ghp_x")).Code);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PullRequestTextNeutralizesMentionsAndOnlyReplacesTheHarnessRegion()
    {
        var branch = new UpstreamBranchRecord(Guid.NewGuid(), Guid.NewGuid(), "fix-login", new string('a', 40),
            "Fix login for @admin <!-- x -->",
            [.. Enumerable.Range(1, UpstreamService.MaximumTurnSummaries + 2).Select(i => $"Agent: turn {i} cc @octocat"), "  ",
                "Agent: fixes #12 and octo/other#3", "Agent: " + new string('z', 500)]);
        var title = UpstreamService.Title(branch);
        Assert.DoesNotContain("@admin", title, StringComparison.Ordinal);
        Assert.Equal("Harness: fix-login", UpstreamService.Title(branch with { Title = "  " }));
        Assert.Equal(GitHubClient.MaximumTitleLength, UpstreamService.Title(branch with { Title = new string('t', 400) }).Length);
        // A cut never splits a surrogate pair (GitHub would receive an unpaired surrogate).
        var emoji = UpstreamService.Title(branch with { Title = new string('t', GitHubClient.MaximumTitleLength - 2) + "😀😀" });
        Assert.True(TextBounds.IsPersistable(emoji));
        Assert.Equal(new string('t', GitHubClient.MaximumTitleLength - 2) + "…", emoji);

        var body = UpstreamService.Body(branch, "https://harness.local/?conversation=1", null);
        Assert.StartsWith(UpstreamService.SummaryStart, body, StringComparison.Ordinal);
        Assert.EndsWith(UpstreamService.SummaryEnd, body, StringComparison.Ordinal);
        Assert.DoesNotContain("@octocat", body, StringComparison.Ordinal);
        Assert.DoesNotContain("#12", body, StringComparison.Ordinal);
        Assert.DoesNotContain("other#3", body, StringComparison.Ordinal);
        Assert.Contains("fixes #\u200b12", body, StringComparison.Ordinal);
        Assert.Equal(2, body.Split("<!--").Length - 1);
        Assert.Contains("[open in Harness](https://harness.local/?conversation=1)", body, StringComparison.Ordinal);
        Assert.Contains("… 4 earlier turns", body, StringComparison.Ordinal);
        Assert.DoesNotContain("turn 1 cc", body, StringComparison.Ordinal);
        Assert.All(body.Split('\n').Where(line => line.StartsWith("- Agent", StringComparison.Ordinal)),
            line => Assert.True(line.Length <= UpstreamService.MaximumSummaryLength + 2));

        var edited = "Reviewer notes above.\n\n" + body + "\n\nAnd below.";
        var refreshed = UpstreamService.Body(branch with { TurnSummaries = ["Agent: only"] }, null, edited);
        Assert.StartsWith("Reviewer notes above.", refreshed, StringComparison.Ordinal);
        Assert.EndsWith("And below.", refreshed, StringComparison.Ordinal);
        Assert.Contains("- Agent: only", refreshed, StringComparison.Ordinal);
        Assert.DoesNotContain("turn 5", refreshed, StringComparison.Ordinal);
        Assert.Equal("Markers removed by a reviewer", UpstreamService.Body(branch, null, "Markers removed by a reviewer"));
    }
}
