using System.Text;
using Xunit;

namespace Harness.Server.Tests;

// The supported .gitignore subset (docs/execution.md), checked as rule decisions and through
// file_search on a real workspace. Expected results follow gitignore(5).
public sealed class GitIgnoreRulesTests : IDisposable
{
    private readonly string _workspace = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "harness-gitignore", Guid.NewGuid().ToString("N"));

    public GitIgnoreRulesTests() => Directory.CreateDirectory(_workspace);

    [Theory]
    [InlineData("*.log", "a.log", false, true)]
    [InlineData("*.log", "src/deep/a.log", false, true)]
    [InlineData("/*.log", "src/a.log", false, null)]
    [InlineData("/*.log", "a.log", false, true)]
    [InlineData("build/", "build", true, true)]
    [InlineData("build/", "build", false, null)]
    [InlineData("build/", "src/build", true, true)]
    [InlineData("doc/frotz", "doc/frotz", true, true)]
    [InlineData("doc/frotz", "a/doc/frotz", true, null)]
    [InlineData("**/foo", "a/b/foo", false, true)]
    [InlineData("**/foo", "foo", false, true)]
    [InlineData("a/**/b", "a/b", false, true)]
    [InlineData("a/**/b", "a/x/y/b", false, true)]
    [InlineData("abc/**", "abc/x/y", false, true)]
    [InlineData("abc/**", "abc", true, null)]
    [InlineData("a?c", "abc", false, true)]
    [InlineData("a?c", "a/c", false, null)]
    [InlineData("a*c", "a/c", false, null)]
    [InlineData("[a-c]x", "bx", false, true)]
    [InlineData("[!a-c]x", "bx", false, null)]
    [InlineData("[!a-c]x", "dx", false, true)]
    [InlineData("\\#name", "#name", false, true)]
    [InlineData("\\!name", "!name", false, true)]
    [InlineData("trail\\ ", "trail ", false, true)]
    [InlineData("trail   ", "trail", false, true)]
    [InlineData("Case", "case", false, null)]
    [InlineData("# comment", "# comment", false, null)]
    [InlineData("a***b", "axyb", false, true)]
    [InlineData("[[:alpha:]]", "a", false, true)]
    [InlineData("[[:alpha:]]", "1", false, null)]
    [InlineData("[![:digit:]]x", "ax", false, true)]
    [InlineData("[![:digit:]]x", "1x", false, null)]
    [InlineData("[[:upper:][:digit:]_]*", "_tmp", false, true)]
    [InlineData("[[:space:]]", " ", false, true)]
    [InlineData("[[:nope:]]", "n", false, null)]
    [InlineData("[[:]x", ":x", false, true)]
    [InlineData("x\\", "x\\", false, null)]
    [InlineData("x\\\\", "x\\", false, true)]
    public void SinglePatternDecisionsFollowGitSemantics(string pattern, string path, bool directory, bool? expected)
    {
        Assert.Equal(expected, GitIgnoreRules.Parse(pattern, "").Decide(path, directory));
    }

    [Fact]
    public void LastMatchingPatternWinsAndNegationReincludes()
    {
        var rules = GitIgnoreRules.Parse("﻿*.log\r\n!keep.log\r\n\r\n# note\n", "");
        Assert.True(rules.Decide("x.log", false));
        Assert.False(rules.Decide("keep.log", false));
        Assert.Null(rules.Decide("x.txt", false));
    }

    [Fact]
    public void NestedRulesAreRelativeToTheirDirectory()
    {
        var rules = GitIgnoreRules.Parse("/gen\n", "pkg");
        Assert.True(rules.Decide("pkg/gen", true));
        Assert.Null(rules.Decide("gen", true));
        Assert.Null(rules.Decide("pkg/sub/gen", true));
        Assert.Null(rules.Decide("pkgx/gen", true));
    }

    [Fact]
    public async Task SearchHonoursNestedNegatedAndDirectoryRulesAndCanOptOut()
    {
        Write(".gitignore", "node_modules/\n*.log\n!keep.log\nout/\n");
        Write("src/app.js", "needle\n");
        Write("src/debug.log", "needle\n");
        Write("src/keep.log", "needle\n");
        Write("node_modules/lib/index.js", "needle\n");
        Write("pkg/.gitignore", "/gen\n!out/\n");
        Write("pkg/gen/x.js", "needle\n");
        Write("pkg/sub/gen/y.js", "needle\n");
        Write("pkg/out/z.js", "needle\n");
        Write("out/w.js", "needle\n");
        Write("out.txt", "needle\n");
        Directory.CreateDirectory(Path(".git"));
        Write(".git/config", "needle\n");

        var respected = await Search(new("needle", ".", null, false, true, true, 50));
        Assert.Equal(new[] { "out.txt", "pkg/out/z.js", "pkg/sub/gen/y.js", "src/app.js", "src/keep.log" },
            respected.Matches.Select(match => match.Path).Order(StringComparer.Ordinal));
        Assert.True(respected.IgnoredEntries >= 5);
        Assert.False(respected.IncludeIgnored);

        var everything = await Search(new("needle", ".", null, false, true, true, 50, IncludeIgnored: true));
        Assert.Equal(10, everything.Matches.Count);
        Assert.Equal(0, everything.IgnoredEntries);
    }

    [Fact]
    public async Task AncestorRulesApplyBelowAnExplicitSearchRootWhichIsItselfAlwaysSearched()
    {
        Write(".gitignore", "*.gen.cs\nvendor/\n");
        Write("src/a.gen.cs", "needle\n");
        Write("src/a.cs", "needle\n");
        Write("vendor/lib.cs", "needle\n");

        var nested = await Search(new("needle", "src", null, false, true, false, 50));
        Assert.Equal("src/a.cs", Assert.Single(nested.Matches).Path);

        var explicitDirectory = await Search(new("needle", "vendor", null, false, true, false, 50));
        Assert.Equal("vendor/lib.cs", Assert.Single(explicitDirectory.Matches).Path);
        var explicitFile = await Search(new("needle", "src/a.gen.cs", null, false, true, false, 50));
        Assert.Single(explicitFile.Matches);
    }

    [Fact]
    public async Task NoMatchesWithIgnoredEntriesSaysHowToIncludeThem()
    {
        Write(".gitignore", "dist/\n");
        Write("dist/bundle.js", "needle\n");

        var result = await Search(new("needle", ".", null, false, true, false, 50));

        Assert.Empty(result.Matches);
        Assert.Contains("include_ignored", result.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnreadableOrOversizedIgnoreFilesAreReportedAndNotApplied()
    {
        Write(".gitignore", "x\n" + new string('#', GitIgnoreRules.MaxFileBytes));
        Write("x", "needle\n");

        var result = await Search(new("needle", ".", null, false, true, false, 50));

        Assert.Equal("x", Assert.Single(result.Matches).Path);
        Assert.Contains(".gitignore file(s) could not be read", result.Warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PatternsBeyondTheApplicableBoundAreReportedAndNotApplied()
    {
        // Every entry is checked against every pattern of its directory chain; the bound keeps a
        // hostile .gitignore from making one scan cost minutes.
        Write(".gitignore", "x\n");
        Write("pkg/.gitignore", string.Concat(Enumerable.Range(0, GitIgnoreRules.MaxApplicablePatterns).Select(index => $"*q{index}z\n")));
        Write("pkg/x", "needle\n");
        Write("pkg/y", "needle\n");

        var result = await Search(new("needle", ".", null, false, true, false, 50));

        // The root file still applies; the nested one, which would exceed the bound, does not.
        Assert.Equal("pkg/y", Assert.Single(result.Matches).Path);
        Assert.Contains(".gitignore file(s) could not be read", result.Warning, StringComparison.Ordinal);
        Assert.Equal(GitIgnoreRules.MaxApplicablePatterns,
            GitIgnoreRules.Parse(string.Concat(Enumerable.Repeat("a\n", GitIgnoreRules.MaxApplicablePatterns)), "").PatternCount);
    }

    [Fact]
    public async Task SymbolicLinkIgnoreFilesAreNotFollowed()
    {
        Write("real-rules", "secret.txt\n");
        File.CreateSymbolicLink(Path(".gitignore"), Path("real-rules"));
        Write("secret.txt", "needle\n");

        var result = await Search(new("needle", ".", null, false, true, false, 50));

        Assert.Contains(result.Matches, match => match.Path == "secret.txt");
        Assert.Null(result.Warning);
    }

    private async Task<FileTools.SearchFileResult> Search(FileTools.SearchFileArguments arguments) =>
        await FileTools.SearchAsync(arguments, _workspace);

    private void Write(string relative, string content)
    {
        var path = Path(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private string Path(string relative) => System.IO.Path.Combine(_workspace, relative);

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
