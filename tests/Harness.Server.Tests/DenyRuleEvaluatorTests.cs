using System.Text;
using Xunit;

namespace Harness.Server.Tests;

public sealed class DenyRuleEvaluatorTests
{
    private static int _position;

    internal static DenyRule Rule(DenyRuleScope scope, DenyRuleKind kind, DenyRuleEffect effect, string pattern,
        PathAccess? access = null, bool enabled = true, string note = "") =>
        new(Guid.NewGuid(), scope, scope == DenyRuleScope.Project ? Guid.Empty : null,
            scope == DenyRuleScope.Agent ? Guid.Empty : null, kind, effect,
            access ?? (kind == DenyRuleKind.Path ? PathAccess.ReadWrite : null), pattern, note, enabled,
            Interlocked.Increment(ref _position), null, 1, DateTime.UnixEpoch, DateTime.UnixEpoch);

    private static DenyRuleEvaluation Evaluate(IEnumerable<DenyRule> rules, string? command = null, string? tool = null,
        (string, PathAccess)[]? paths = null, IBashParser? parser = null, IReadOnlyList<DenyRule>? fileRules = null,
        string? fileError = null, Dictionary<string, string>? scripts = null)
    {
        var set = DenyRuleSet.Create(rules, fileRules, fileError);
        return DenyRuleEvaluator.Evaluate(set, new(tool, command, paths ?? []),
            () => new BashCommandAnalyzer(parser ?? BashParserTests.Native, parser is null ? null : "test parser",
                scripts is null ? null : new MemoryScriptReader(scripts), BashCommandAnalysisTests.Root),
            BashCommandAnalysisTests.Root);
    }

    private static DenyRule Shell(DenyRuleScope scope, DenyRuleEffect effect, string pattern) =>
        Rule(scope, DenyRuleKind.Shell, effect, pattern);

    [Fact]
    public void DenyInAnyScopeBeatsAnAllowInAMoreSpecificScope()
    {
        var evaluation = Evaluate([
            Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git push *"),
            Shell(DenyRuleScope.Agent, DenyRuleEffect.Allow, "git push *")], "git push origin");
        var denial = Assert.Single(evaluation.Denials);
        Assert.Equal(DenyRuleScope.Global, denial.Scope);
        Assert.Equal(2, evaluation.Matches.Count);
    }

    [Fact]
    public void LastMatchingRuleWinsWithinAScope()
    {
        DenyRule[] carveOut = [
            Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git *"),
            Shell(DenyRuleScope.Global, DenyRuleEffect.Allow, "git status *")];
        Assert.Empty(Evaluate(carveOut, "git status -s").Denials);
        Assert.Single(Evaluate(carveOut, "git push").Denials);
        DenyRule[] reversed = [
            Shell(DenyRuleScope.Global, DenyRuleEffect.Allow, "git status *"),
            Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git *")];
        Assert.Single(Evaluate(reversed, "git status -s").Denials);
    }

    [Fact]
    public void ADisabledRuleDoesNotApply()
    {
        Assert.Empty(Evaluate([Rule(DenyRuleScope.Global, DenyRuleKind.Shell, DenyRuleEffect.Deny, "git *", enabled: false)],
            "git push").Denials);
    }

    [Fact]
    public void PossibleMatchesDenyButNeverAllow()
    {
        var denied = Evaluate([Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git push *")], "git $op origin");
        Assert.True(Assert.Single(denied.Denials).Uncertain);
        Assert.Contains("Write the value literally", denied.Denials[0].Suggestion, StringComparison.Ordinal);
        // An uncertain allow cannot lift a deny; a definite allow later in the scope can.
        Assert.Single(Evaluate([
            Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git *"),
            Shell(DenyRuleScope.Global, DenyRuleEffect.Allow, "git status *")], "git $op").Denials);
        Assert.Empty(Evaluate([
            Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git push *"),
            Shell(DenyRuleScope.Global, DenyRuleEffect.Allow, "git * origin")], "git $op origin").Denials);
    }

    [Fact]
    public void AComparisonTooLongToFinishDeniesButNeverAllows()
    {
        // Thousands of characters against hundreds of wildcards exhaust the comparison before it can decide.
        var word = new string('a', 20_000);
        var wildcards = string.Concat(Enumerable.Repeat("a*", 400)) + "b";
        Assert.True(Assert.Single(Evaluate([Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, $"echo {wildcards}")],
            $"echo {word}").Denials).Uncertain);
        Assert.Single(Evaluate([
            Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "echo *"),
            Shell(DenyRuleScope.Global, DenyRuleEffect.Allow, $"echo {wildcards}")], $"echo {word}").Denials);
    }

    [Fact]
    public void TheMostSpecificDenyingScopeIsReportedOncePerSubject()
    {
        var evaluation = Evaluate([
            Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git push *"),
            Shell(DenyRuleScope.Project, DenyRuleEffect.Deny, "git push *"),
            Shell(DenyRuleScope.Agent, DenyRuleEffect.Deny, "git *")], "git push && git pull");
        Assert.Equal(new DenyRuleScope?[] { DenyRuleScope.Agent, DenyRuleScope.Agent }, evaluation.Denials.Select(denial => denial.Scope));
        Assert.Equal(new[] { "git push", "git pull" }, evaluation.Denials.Select(denial => denial.Subject));
    }

    [Fact]
    public void NothingIsParsedWithoutApplicableShellOrPathDenyRules()
    {
        static BashCommandAnalyzer Unused() => throw new InvalidOperationException("The analyzer must not be created.");
        foreach (var rules in new[]
                 {
                     Array.Empty<DenyRule>(),
                     [Rule(DenyRuleScope.Global, DenyRuleKind.Tool, DenyRuleEffect.Deny, "web_search")],
                     [Shell(DenyRuleScope.Global, DenyRuleEffect.Allow, "git *")],
                     [Rule(DenyRuleScope.Global, DenyRuleKind.Shell, DenyRuleEffect.Deny, "git *", enabled: false)],
                 })
        {
            var evaluation = DenyRuleEvaluator.Evaluate(DenyRuleSet.Create(rules, null, null),
                new(ExecTool.Name, "eval \"$x\"", []), Unused, BashCommandAnalysisTests.Root);
            Assert.Null(evaluation.Analysis);
            Assert.Empty(evaluation.Denials);
        }
    }

    [Fact]
    public void OpaqueCommandsAreDeniedWhenShellOrPathRulesApply()
    {
        var shell = Evaluate([Shell(DenyRuleScope.Agent, DenyRuleEffect.Deny, "git push *")], "eval \"$generated\"");
        var denial = Assert.Single(shell.Denials);
        Assert.Equal("eval of text computed at run time", denial.Construct);
        Assert.Contains("cannot be checked", denial.Reason, StringComparison.Ordinal);
        var path = Evaluate([Rule(DenyRuleScope.Global, DenyRuleKind.Path, DenyRuleEffect.Deny, ".env*", PathAccess.Read)],
            "$tool .env");
        Assert.Equal("command name computed at run time", Assert.Single(path.Denials).Construct);
    }

    [Fact]
    public void AMissingParserFailsClosedWhenRulesApply()
    {
        var evaluation = DenyRuleEvaluator.Evaluate(
            DenyRuleSet.Create([Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git push *")], null, null),
            new(ExecTool.Name, "ls", []),
            () => new BashCommandAnalyzer(null, "libharness_bash.so could not be loaded", null, BashCommandAnalysisTests.Root),
            BashCommandAnalysisTests.Root);
        var denial = Assert.Single(evaluation.Denials);
        Assert.Equal("parser unavailable", denial.Construct);
        Assert.Contains("libharness_bash.so could not be loaded", denial.Suggestion, StringComparison.Ordinal);
    }

    [Fact]
    public void ComputedProgramNamesAreMatchedAsPossibleMatches()
    {
        DenyRule[] rules = [Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git push *")];
        // A literal basename decides; a partly known basename could match.
        Assert.False(Assert.Single(Evaluate(rules, "\"$tools/git\" push origin").Denials).Uncertain);
        Assert.True(Assert.Single(Evaluate(rules, "\"$x\"git push origin").Denials).Uncertain);
        Assert.Empty(Evaluate(rules, "\"$dir/proof-lifecycle\" push").Denials);
        Assert.Empty(Evaluate(rules, "\"$dir/proof-lifecycle\" --run").Analysis!.Opaque);
        // A propagated literal name is a definite match.
        Assert.False(Assert.Single(Evaluate(rules, "g=git; \"$g\" push").Denials).Uncertain);
        // Bound parameters let the rule see the wrapped command.
        Assert.Single(Evaluate(rules, "run() { \"$@\"; }; run git push --force").Denials);
        Assert.Empty(Evaluate(rules, "run() { \"$@\"; }; run git status").Denials);
    }

    [Fact]
    public void UnquotedGlobsAndBracesInACommandNameAreOpaque()
    {
        DenyRule[] rules = [Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git push *")];
        // An unquoted glob in the command name expands before running, so the real program cannot be
        // read: deny by default rather than treating the literal 'git*' text as a non-match.
        foreach (var command in new[] { "git* push origin", "rm* -rf", "*sh script" })
            Assert.Contains(Evaluate(rules, command).Analysis!.Opaque,
                opaque => opaque.Construct == "command name with a glob or brace");
        // '?', '[' and '{' command names do not parse in bash; they are denied as opaque anyway.
        foreach (var command in new[] { "g?t push origin", "[g]it push origin", "{git,hg} push origin" })
            Assert.NotEmpty(Evaluate(rules, command).Analysis!.Opaque);
        // A quoted name is literal and does not expand, so a non-match stays a non-match.
        Assert.Empty(Evaluate(rules, "'git*' push origin").Denials);
        Assert.Empty(Evaluate(rules, "'git*' push origin").Analysis!.Opaque);
    }

    [Fact]
    public void RunTimePathOperandsArePossibleMatchesOfPathRules()
    {
        DenyRule[] rules = [Rule(DenyRuleScope.Global, DenyRuleKind.Path, DenyRuleEffect.Deny, ".env*", PathAccess.Read)];
        // A fully run-time operand could name a denied path.
        Assert.True(Assert.Single(Evaluate(rules, "cat \"$f\"").Denials).Uncertain);
        Assert.True(Assert.Single(Evaluate(rules, "f=.env; cat \"$dir/$f\"").Denials).Uncertain);
        // An unrelated literal operand is not a match.
        Assert.Empty(Evaluate(rules, "cat README.md").Denials);
    }

    [Fact]
    public void BraceListsInArgumentsAreMatchedAsTheWordsTheyBecome()
    {
        DenyRule[] rules = [Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git push * --force *"),
            Rule(DenyRuleScope.Global, DenyRuleKind.Path, DenyRuleEffect.Deny, "config/prod.env", PathAccess.Read)];
        Assert.Single(Evaluate(rules, "git push origin {main,--force}").Denials);
        Assert.Single(Evaluate(rules, "sudo {git,push,--force}").Denials);
        Assert.Single(Evaluate(rules, "cat config/{dev,prod}.env").Denials);
        Assert.Single(Evaluate(rules, "cp config/{prod.env,x} /tmp").Denials);
        // Globs match dot files here.
        DenyRule[] hidden = [Rule(DenyRuleScope.Global, DenyRuleKind.Path, DenyRuleEffect.Deny, ".env", PathAccess.Read)];
        Assert.Empty(Evaluate(hidden, "cat *").Denials);
        foreach (var command in new[] { "shopt -s dotglob; cat *", "bash -O dotglob -c 'cat *'", "GLOBIGNORE=x; cat *", "env BASHOPTS=dotglob bash -c 'cat *'" })
            Assert.Single(Evaluate(hidden, command).Denials);
        Assert.Empty(Evaluate(rules, "cat config/'{dev,prod}'.env").Denials);
        Assert.Empty(Evaluate(rules, "cat config/{dev,test}.env").Denials);
        // 2 to the 40th words.
        var endless = string.Concat(Enumerable.Repeat("{a,b}", 40));
        Assert.Equal("brace list", Assert.Single(Evaluate(rules, $"echo {endless}; echo {endless}").Denials).Construct);
    }

    [Fact]
    public void ToolRulesMatchExactNames()
    {
        DenyRule[] rules = [Rule(DenyRuleScope.Agent, DenyRuleKind.Tool, DenyRuleEffect.Deny, ExecInteractiveTool.Name, note: "Use exec.")];
        var denial = Assert.Single(Evaluate(rules, tool: ExecInteractiveTool.Name).Denials);
        Assert.Contains("Rule note: Use exec.", denial.Reason, StringComparison.Ordinal);
        Assert.Empty(Evaluate(rules, tool: ExecTool.Name).Denials);
    }

    [Fact]
    public void EveryCloakToolIncludingMusicCanBeNamedByAToolRule()
    {
        foreach (var name in new[] { CloakTools.StreamsName, CloakTools.UserName, CloakTools.CaptureName, CloakTools.MusicName })
            Assert.NotNull(DenyRuleValidation.Validate("tool", "deny", null, name, "", out _));
    }

    [Fact]
    public void APlaywrightPageRuleCoversAllThreeBrowserTools()
    {
        DenyRule[] page = [Rule(DenyRuleScope.Agent, DenyRuleKind.Tool, DenyRuleEffect.Deny, PlaywrightPageTool.Name)];
        foreach (var tool in new[] { PlaywrightPageTool.Name, PlaywrightPageTool.ActName, PlaywrightPageTool.InspectName })
            Assert.Single(Evaluate(page, tool: tool).Denials);
        // A rule on one of the newer tools stays exact.
        DenyRule[] act = [Rule(DenyRuleScope.Agent, DenyRuleKind.Tool, DenyRuleEffect.Deny, PlaywrightPageTool.ActName)];
        Assert.Single(Evaluate(act, tool: PlaywrightPageTool.ActName).Denials);
        Assert.Empty(Evaluate(act, tool: PlaywrightPageTool.Name).Denials);
        Assert.Empty(Evaluate(act, tool: PlaywrightPageTool.InspectName).Denials);
    }

    [Fact]
    public void PathRulesApplyByAccessToFileToolsAndShellOperands()
    {
        DenyRule[] rules = [
            Rule(DenyRuleScope.Global, DenyRuleKind.Path, DenyRuleEffect.Deny, ".env*", PathAccess.Read),
            Rule(DenyRuleScope.Global, DenyRuleKind.Path, DenyRuleEffect.Deny, ".git", PathAccess.Write)];
        Assert.Single(Evaluate(rules, paths: [(".env", PathAccess.Read)]).Denials);
        Assert.Empty(Evaluate(rules, paths: [(".env", PathAccess.Write)]).Denials);
        Assert.Single(Evaluate(rules, paths: [(".git/config", PathAccess.ReadWrite)]).Denials);
        Assert.Empty(Evaluate(rules, paths: [(".git/config", PathAccess.Read)]).Denials);
        Assert.Single(Evaluate(rules, "cat app/.env.local").Denials);
        Assert.Single(Evaluate(rules, "echo x > .git/hooks/pre-commit").Denials);
        Assert.Single(Evaluate(rules, "rm -rf .git").Denials);
        Assert.Empty(Evaluate(rules, "echo .env > notes && git commit -m x").Denials);
        var glob = Assert.Single(Evaluate(rules, "cat .e*").Denials);
        Assert.True(glob.Uncertain);
    }

    [Fact]
    public void ScriptsRunByPathAreCheckedWithTheSameRules()
    {
        var evaluation = Evaluate([Shell(DenyRuleScope.Global, DenyRuleEffect.Deny, "git push *")], "./release.sh",
            scripts: new() { ["release.sh"] = "#!/bin/bash\nnpm test\ngit push origin main\n" });
        var denial = Assert.Single(evaluation.Denials);
        Assert.Equal("git push origin main", denial.Subject);
        Assert.Contains("script run by path 'release.sh'", denial.Construct, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("regular")]
    [InlineData("missing")]
    [InlineData("link_inside")]
    [InlineData("link_outside")]
    public void TheProjectRulesFileIsReadOnlyAsARegularFileInsideTheRoot(string layout)
    {
        Assert.SkipWhen(!OperatingSystem.IsLinux(), "Confined reads use openat2.");
        var directory = Directory.CreateTempSubdirectory("harness-rules-file-");
        try
        {
            var root = Path.Combine(directory.FullName, "root");
            Directory.CreateDirectory(Path.Combine(root, ".harness"));
            const string valid = "{\"version\":1,\"rules\":[{\"effect\":\"deny\",\"kind\":\"tool\",\"pattern\":\"exec\"}]}";
            var rulesPath = Path.Combine(root, ProjectRulesFile.RelativePath);
            switch (layout)
            {
                case "regular":
                    File.WriteAllText(rulesPath, valid);
                    break;
                case "link_inside":
                    File.WriteAllText(Path.Combine(root, "rules.json"), valid);
                    File.CreateSymbolicLink(rulesPath, "../rules.json");
                    break;
                case "link_outside":
                    var outside = Path.Combine(directory.FullName, "outside.json");
                    File.WriteAllText(outside, valid);
                    File.CreateSymbolicLink(rulesPath, outside);
                    break;
            }
            var rules = DenyRuleToolPolicy.ReadProjectRulesFile(root, Guid.NewGuid(), out var error);
            switch (layout)
            {
                case "regular":
                    Assert.Null(error);
                    Assert.Single(rules!);
                    break;
                case "missing":
                    Assert.Null(error);
                    Assert.Null(rules);
                    break;
                default:
                    // A link fails closed instead of silently dropping (or following) the project's rules.
                    Assert.Null(rules);
                    Assert.Contains("not a symbolic link", error, StringComparison.Ordinal);
                    break;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void AnInvalidProjectRulesFileFailsClosedExceptForTheFileItself()
    {
        const string error = ".harness/rules is not valid JSON.";
        Assert.Contains("invalid project rules file", Evaluate([], "ls", fileError: error).Denials.Single().Construct, StringComparison.Ordinal);
        Assert.Single(Evaluate([], tool: ExecTool.Name, fileError: error).Denials);
        Assert.Single(Evaluate([], paths: [("src/a.c", PathAccess.Read)], fileError: error).Denials);
        Assert.Empty(Evaluate([], tool: FileTools.EditName, paths: [(ProjectRulesFile.RelativePath, PathAccess.ReadWrite)], fileError: error).Denials);
    }

    [Fact]
    public void SettingsProjectRulesFollowTheRulesFileWithinTheProjectScope()
    {
        var fileRules = ProjectRulesFile.Parse(Encoding.UTF8.GetBytes(
            """{"version":1,"rules":[{"effect":"allow","kind":"shell","pattern":"git switch *"}]}"""), Guid.Empty, out var error)!;
        Assert.Null(error);
        // The Settings project rule comes later in the scope, so it decides.
        Assert.Single(Evaluate([Shell(DenyRuleScope.Project, DenyRuleEffect.Deny, "git switch *")], "git switch main",
            fileRules: fileRules).Denials);
        var fileDeny = ProjectRulesFile.Parse(Encoding.UTF8.GetBytes(
            """{"version":1,"rules":[{"effect":"deny","kind":"shell","pattern":"make deploy *","note":"CI deploys."}]}"""), Guid.Empty, out _)!;
        var denial = Assert.Single(Evaluate([], "make deploy prod", fileRules: fileDeny).Denials);
        Assert.Contains("from .harness/rules", denial.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("git checkout main", true)]
    [InlineData("git checkout -b other", true)]
    [InlineData("git switch -c other", true)]
    [InlineData("git checkout -- src/a.c", false)]
    [InlineData("git checkout HEAD~1 -- src/a.c", false)]
    [InlineData("git restore src/a.c", false)]
    public void ProjectDefaultsKeepAConversationOnItsBranch(string command, bool denied)
    {
        var rules = DenyRuleDefaults.Project.Select(rule =>
            Rule(DenyRuleScope.Project, rule.Kind, rule.Effect, rule.Pattern, rule.Access));
        Assert.Equal(denied, Evaluate(rules, command).Denials.Count > 0);
    }

    [Fact]
    public void EveryDefaultRuleIsValid()
    {
        foreach (var rule in DenyRuleDefaults.Global.Concat(DenyRuleDefaults.Project))
        {
            Assert.NotNull(DenyRuleValidation.Validate(DenyRuleNames.Kind(rule.Kind), DenyRuleNames.Effect(rule.Effect),
                DenyRuleNames.Access(rule.Access), rule.Pattern, rule.Note, out var error));
            Assert.Null(error);
        }
        var defaults = DenyRuleDefaults.Global.Select(rule => Rule(DenyRuleScope.Global, rule.Kind, rule.Effect, rule.Pattern, rule.Access)).ToArray();
        Assert.Single(Evaluate(defaults, "git push --force").Denials);
        Assert.Single(Evaluate(defaults, "rm -rf .").Denials);
        Assert.Single(Evaluate(defaults, paths: [(".git/config", PathAccess.Write)]).Denials);
        Assert.Empty(Evaluate(defaults, "git status && npm test && rm -rf build && git push origin feature").Denials);
    }

    [Theory]
    [InlineData("shell", "deny", null, "git push *", null)]
    [InlineData("tool", "allow", null, "exec", null)]
    [InlineData("path", "deny", "read_write", "secrets/**", null)]
    [InlineData("network", "deny", null, "example.com", "reserved")]
    [InlineData("shell", "ask", null, "git push *", "reserved")]
    [InlineData("tool", "deny", null, "no_such_tool", "is neither")]
    [InlineData("path", "deny", null, ".env", "access")]
    [InlineData("shell", "deny", "read", "git *", "Only path rules")]
    [InlineData("shell", "block", null, "git *", "Effect")]
    [InlineData("shell", "deny", null, " git *", "surrounding whitespace")]
    [InlineData("shell", "deny", null, "git [x", "unterminated")]
    [InlineData("path", "deny", "write", "!x", "cannot start with '!'")]
    public void DefinitionsAreValidatedStrictly(string kind, string effect, string? access, string pattern, string? expectedError)
    {
        var definition = DenyRuleValidation.Validate(kind, effect, access, pattern, "note", out var error);
        if (expectedError is null)
        {
            Assert.NotNull(definition);
            Assert.Null(error);
        }
        else
        {
            Assert.Null(definition);
            Assert.Contains(expectedError, error, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("""{"version":1,"rules":[]}""", null)]
    [InlineData("""{"version":2,"rules":[]}""", "\"version\": 1")]
    [InlineData("""{"version":1}""", "\"rules\" array")]
    [InlineData("""{"version":1,"rules":[],"extra":true}""", "unknown property 'extra'")]
    [InlineData("""{"version":1,"rules":[{"effect":"deny","kind":"shell","pattern":"x","colour":"red"}]}""", "unknown property 'colour'")]
    [InlineData("""{"version":1,"version":1,"rules":[]}""", "not valid JSON")]
    [InlineData("""{"version":1,"rules":[],}""", "not valid JSON")]
    [InlineData("// comment\n{\"version\":1,\"rules\":[]}", "not valid JSON")]
    [InlineData("""{"version":1,"rules":[{"effect":"ask","kind":"shell","pattern":"x"}]}""", "rule 1: The 'ask' effect")]
    [InlineData("""{"version":1,"rules":[{"effect":"deny","kind":"shell","pattern":1}]}""", "must be a string")]
    [InlineData("""{"version":1,"rules":["deny shell x"]}""", "must be an object")]
    [InlineData("""[]""", "must be a JSON object")]
    public void TheProjectRulesFileIsParsedStrictly(string content, string? expectedError)
    {
        var rules = ProjectRulesFile.Parse(Encoding.UTF8.GetBytes(content), Guid.Empty, out var error);
        if (expectedError is null)
        {
            Assert.NotNull(rules);
            Assert.Null(error);
        }
        else
        {
            Assert.Null(rules);
            Assert.Contains(expectedError, error, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TheProjectRulesFileIsBounded()
    {
        var many = "{\"version\":1,\"rules\":[" + string.Join(',', Enumerable.Repeat(
            "{\"effect\":\"deny\",\"kind\":\"tool\",\"pattern\":\"exec\"}", ProjectRulesFile.MaxRules + 1)) + "]}";
        Assert.Contains("more than", ProjectRulesFile.Parse(Encoding.UTF8.GetBytes(many), Guid.Empty, out var error) is null ? error : "", StringComparison.Ordinal);
        Assert.Null(ProjectRulesFile.Parse(new byte[ProjectRulesFile.MaxBytes + 1], Guid.Empty, out error));
        Assert.Contains("exceeds", error, StringComparison.Ordinal);
        var ordered = ProjectRulesFile.Parse(Encoding.UTF8.GetBytes("""
            {"version":1,"rules":[
              {"effect":"deny","kind":"path","access":"read","pattern":"secrets/**","note":"Vault copies."},
              {"effect":"allow","kind":"path","access":"read","pattern":"secrets/README.md"}]}
            """), Guid.Empty, out error)!;
        Assert.Equal(new[] { "secrets/**", "secrets/README.md" }, ordered.Select(rule => rule.Pattern));
        Assert.All(ordered, rule => Assert.Equal(DenyRuleSource.ProjectFile, rule.Source));
        Assert.Empty(Evaluate([], paths: [("secrets/README.md", PathAccess.Read)], fileRules: ordered).Denials);
        Assert.Single(Evaluate([], paths: [("secrets/key.pem", PathAccess.Read)], fileRules: ordered).Denials);
    }
}
