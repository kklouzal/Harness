using Xunit;

namespace Harness.Server.Tests;

public sealed class DenyRulePatternTests
{
    private static ShellCommandPattern Shell(string pattern) =>
        ShellCommandPattern.TryParse(pattern, out var error) ?? throw new InvalidOperationException(error);

    private static PatternMatch MatchCommand(string pattern, string command)
    {
        var analysis = BashCommandAnalysisTests.Analyze(command);
        Assert.Empty(analysis.Opaque);
        var compiled = Shell(pattern);
        return analysis.Commands.Select(invocation => compiled.Match(invocation.Argv)).Max();
    }

    [Theory]
    [InlineData("git push *", "git push", "Definite")]
    [InlineData("git push *", "git push origin main", "Definite")]
    [InlineData("git push *", "git pull origin", "None")]
    [InlineData("git push *", "git pushx", "None")]
    [InlineData("git push", "git push origin", "None")]
    [InlineData("git push *", "/usr/bin/git push -f", "Definite")]
    [InlineData("git push *", "'git' \"push\" x", "Definite")]
    [InlineData("git push *", "cd repo && git push", "Definite")]
    [InlineData("git push *", "echo $(git push)", "Definite")]
    [InlineData("git push *", "git $op --force", "Possible")]
    [InlineData("git push *", "git \"pu$x\"", "Possible")]
    [InlineData("git push *", "git \"pl$x\"", "None")]
    [InlineData("npm run *", "npm run \"$script\"", "Definite")]
    [InlineData("rm -rf /*", "rm -rf /", "Definite")]
    [InlineData("rm -rf /*", "rm -rf /usr/lib", "Definite")]
    [InlineData("rm -rf /*", "rm -rf build", "None")]
    [InlineData("docker {compose,stack} * down", "docker compose -f x.yml down", "Definite")]
    [InlineData("docker {compose,stack} * down", "docker stack down", "Definite")]
    [InlineData("docker {compose,stack} * down", "docker run down", "None")]
    [InlineData("echo a\\ b", "echo 'a b'", "Definite")]
    [InlineData("echo \\*", "echo '*'", "Definite")]
    [InlineData("echo \\*", "echo x", "None")]
    [InlineData("make [a-c]*", "make build", "Definite")]
    [InlineData("make [!a-c]*", "make build", "None")]
    [InlineData("make ?", "make x", "Definite")]
    [InlineData("*", "anything at all", "Definite")]
    public void ShellPatternsMatchTokenWise(string pattern, string command, string expected) =>
        Assert.Equal(Enum.Parse<PatternMatch>(expected), MatchCommand(pattern, command));

    [Theory]
    [InlineData("git push --force", true)]
    [InlineData("git push --force-with-lease=main origin", true)]
    [InlineData("git push --force-if-includes", true)]
    [InlineData("git push -f", true)]
    [InlineData("git push -fu origin main", true)]
    [InlineData("git push -uf origin main", true)]
    [InlineData("git push origin +main", true)]
    [InlineData("git push origin +HEAD:main", true)]
    [InlineData("git -C repo push -f", true)]
    [InlineData("git push \"$remote\" --force", true)]
    [InlineData("git push", false)]
    [InlineData("git push -u origin feature", false)]
    [InlineData("git push --follow-tags", false)]
    [InlineData("git push --tags origin", false)]
    [InlineData("git commit -m force", false)]
    public void DefaultForcePushRuleCoversForceForms(string command, bool denied)
    {
        var pattern = DenyRuleDefaults.Global.Single(rule => rule.Key == "force-push").Pattern;
        Assert.Equal(denied ? PatternMatch.Definite : PatternMatch.None, MatchCommand(pattern, command));
    }

    [Theory]
    [InlineData("rm -rf .", true)]
    [InlineData("rm -rf ./", true)]
    [InlineData("rm -Rf *", true)]
    [InlineData("rm -r -f ./*", true)]
    [InlineData("rm --recursive --force -- .", true)]
    [InlineData("rm -rf build *", true)]
    [InlineData("rm -fr .", true)]
    [InlineData("rm -rf build", false)]
    [InlineData("rm -rf *.o", false)]
    [InlineData("rm -rf \"$tmp\"", false)]
    [InlineData("rm file .", false)]
    public void DefaultRootRemovalRuleCoversRecursiveRootDeletes(string command, bool denied)
    {
        var pattern = DenyRuleDefaults.Global.Single(rule => rule.Key == "rm-root").Pattern;
        Assert.Equal(denied ? PatternMatch.Definite : PatternMatch.None, MatchCommand(pattern, command));
    }

    [Theory]
    [InlineData("")]
    [InlineData("git [push")]
    [InlineData("git {push}")]
    [InlineData("git {a,{b,c}}")]
    [InlineData("git {push,pull")]
    [InlineData("git push}")]
    [InlineData("git push \\")]
    public void InvalidShellPatternsAreRejectedWithAReason(string pattern)
    {
        Assert.Null(ShellCommandPattern.TryParse(pattern, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    private static PathRulePattern PathPattern(string pattern) =>
        PathRulePattern.TryParse(pattern, out var error) ?? throw new InvalidOperationException(error);

    [Theory]
    [InlineData(".env*", ".env", true)]
    [InlineData(".env*", ".env.local", true)]
    [InlineData(".env*", "app/.env", true)]
    [InlineData(".env*", ".env.d/key", true)]
    [InlineData(".env*", "env", false)]
    [InlineData(".env*", "x.env", false)]
    [InlineData("secrets/**", "secrets/a", true)]
    [InlineData("secrets/**", "secrets/a/b", true)]
    [InlineData("secrets/**", "secrets", false)]
    [InlineData("secrets/**", "app/secrets/a", false)]
    [InlineData("secrets", "app/secrets/a", true)]
    [InlineData("/build", "build/out", true)]
    [InlineData("/build", "src/build", false)]
    [InlineData(".git", ".git", true)]
    [InlineData(".git", ".git/hooks/pre-commit", true)]
    [InlineData(".git", "vendor/lib/.git/HEAD", true)]
    [InlineData(".git", ".github/workflows/ci.yml", false)]
    [InlineData("**/node_modules", "node_modules/x", true)]
    [InlineData("**/node_modules", "a/b/node_modules", true)]
    [InlineData("a/**/b", "a/b", true)]
    [InlineData("a/**/b", "a/x/y/b/c", true)]
    [InlineData("a/**/b", "a/xb", false)]
    [InlineData("*.log", "deep/dir/run.log", true)]
    [InlineData("*.log", "run.log.txt", false)]
    [InlineData("logs/*.log", "logs/a/b.log", false)]
    [InlineData("[ab].txt", "b.txt", true)]
    [InlineData("[!ab].txt", "b.txt", false)]
    [InlineData("dir/", "dir/file", true)]
    [InlineData("\\*.txt", "*.txt", true)]
    [InlineData("\\*.txt", "a.txt", false)]
    public void PathPatternsFollowGitignoreGlobs(string pattern, string path, bool matches) =>
        Assert.Equal(matches, PathPattern(pattern).Match(path) == PatternMatch.Definite);

    [Theory]
    [InlineData("!keep")]
    [InlineData("a/../b")]
    [InlineData("**")]
    [InlineData("a//b")]
    [InlineData("./x")]
    [InlineData("[a")]
    [InlineData("/")]
    public void InvalidPathPatternsAreRejected(string pattern)
    {
        Assert.Null(PathRulePattern.TryParse(pattern, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("cat \"$dir/.env\"", "Definite")]
    // A fully run-time operand could name a denied path: a possible match, not a free pass.
    [InlineData("cat \"$file\"", "Possible")]
    [InlineData("cat .e*", "Possible")]
    [InlineData("cat .*", "Possible")]
    [InlineData("cat *", "None")]
    [InlineData("cat ./.env", "Definite")]
    [InlineData("cat /workspaces/agent-1/app/.env.local", "Definite")]
    [InlineData("cat /srv/harness/workspaces/agent-1/.env", "Definite")]
    [InlineData("cat /etc/.env", "None")]
    [InlineData("cat ../.env", "None")]
    [InlineData("cat '.e*'", "None")]
    [InlineData("cat ~/.env", "Definite")]
    // Bracket expressions as bash reads them.
    [InlineData("cat .en[[:lower:]]", "Possible")]
    [InlineData("cat .en[]v]", "Possible")]
    [InlineData("cat .en[!]x]", "Possible")]
    [InlineData("cat .en[\"v\"]", "Possible")]
    [InlineData("cat .en[$x", "Possible")]
    [InlineData("cat .en[a/v]", "None")]
    public void ShellPathOperandsResolveAgainstTheRoot(string command, string expected)
    {
        Assert.Equal(Enum.Parse<PatternMatch>(expected), MatchOperand(".env*", command));
    }

    // A pattern that starts at the root matches only what the dot segments and the root's own path leave of the operand.
    [Theory]
    [InlineData("cat src/../secrets/*", "Possible")]
    [InlineData("cat a*/../secrets/key", "Definite")]
    [InlineData("cat .//./secrets/*", "Possible")]
    [InlineData("cat ~/../secrets/$x", "Definite")]
    [InlineData("cat ~+/secrets/key", "Definite")]
    [InlineData("cat \"src/$x/../../secrets/key\"", "Possible")]
    [InlineData("cat ../agent-1/secrets/key", "Definite")]
    [InlineData("cat ../agent-?/secrets/key", "Definite")]
    [InlineData("cat //workspaces/agent-1/secrets/key", "Definite")]
    [InlineData("cat /tmp/../workspaces/agent-1/secrets/key", "Definite")]
    [InlineData("cat /workspaces/*/secrets/key", "Definite")]
    [InlineData("cat \"/workspaces/$id/secrets/key\"", "Possible")]
    [InlineData("cat \"/work$x/key\"", "Possible")]
    [InlineData("cat /proc/self/cwd/secrets/key", "Definite")]
    [InlineData("cat /proc/$$/root/workspaces/agent-1/secrets/key", "Definite")]
    [InlineData("cat ~agent/../workspaces/agent-1/secrets/key", "Possible")]
    [InlineData("sh -c 'cat .*/agent-1/secrets/key'", "Possible")]
    [InlineData("cat < {secrets/key,}", "Definite")]
    [InlineData("HOME=.; cat ~/secrets/key", "Possible")]
    [InlineData("shopt -s nocaseglob; cat SECRET[S]/key", "Possible")]
    [InlineData("shopt -s globstar; cat **/key", "Possible")]
    [InlineData("cat SECRET[S]/key", "None")]
    [InlineData("cat ~/secrets/key", "None")]
    [InlineData("cat .a*/agent-1/secrets/key", "None")]
    [InlineData("cat /proc/self/status", "None")]
    [InlineData("cat src/*", "None")]
    [InlineData("cat \"src/$x\"", "None")]
    [InlineData("cat ../agent-2/secrets/key", "None")]
    [InlineData("cat /workspaces/x*/secrets/key", "None")]
    [InlineData("cat \"/etc/$x\"", "None")]
    [InlineData("cat /workspaces", "None")]
    [InlineData("cat ../../../secrets/key", "None")]
    public void ShellPathOperandsAreResolvedAroundGlobsAndValues(string command, string expected) =>
        Assert.Equal(Enum.Parse<PatternMatch>(expected), MatchOperand("secrets/**", command));

    private static PatternMatch MatchOperand(string pattern, string command)
    {
        var analysis = BashCommandAnalysisTests.Analyze(command);
        var path = Assert.Single(analysis.Paths).Path.WithRunTime(analysis.GlobsChanged, analysis.HomeAssigned);
        var elements = DenyRuleEvaluator.ShellPathElements(path, BashCommandAnalysisTests.Root);
        return elements is null ? PatternMatch.None : PathPattern(pattern).Match(elements);
    }
}
