using System.Text;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// Project-wide diagnostics without a database: the turn frame (content, bound, change detection,
/// absence), the project-check reply boundary, the tool's project-scope arguments and the cursor.
/// </summary>
public sealed class ProjectDiagnosticsTests
{
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";
    private const string Tree = "fedcba9876543210fedcba9876543210fedcba98";
    private static readonly DateTime At = new(2026, 10, 28, 14, 3, 0, DateTimeKind.Utc);

    private static ProjectSummaryState State(LanguageDiagnosticTotals totals, IReadOnlyList<SummaryFile>? top = null,
        IReadOnlyList<SummaryItem>? samples = null, IReadOnlyList<SummaryCheck>? checks = null, bool dirty = false, string? latest = Tree,
        int files = 0)
    {
        var summary = new ProjectDiagnosticsSummary(Commit, Tree, dirty, At, totals, files, top ?? [], samples ?? [],
            checks ?? [new("rust", "clippy", "ok", ProjectDiagnosticCoverage.Root, true, false),
                new("rust", ProjectDiagnostics.LanguageServerCheck, "ok", ProjectDiagnosticCoverage.OpenFiles, true, false)]);
        // A later checkpoint than the analysed one; its tree decides whether files changed since.
        return new(summary, ProjectDiagnosticsStore.SummaryKey(summary), 1, 3, 4, latest);
    }

    private static ProjectSummaryState Typical(bool dirty = false, string? latest = Tree) => State(new(2, 1, 0, 1),
        [new("src/main.rs", 2, 0, 0, 0), new("src/lib.rs", 0, 1, 0, 1)],
        [new("src/main.rs", 10, 5, "error", "mismatched types", "rustc", "E0308"), new("src/main.rs", 12, 1, "error", "unresolved import", "rustc", null),
            new("src/lib.rs", 3, 9, "warning", "unused variable: `x`", "clippy", "unused_variables"), new("src/lib.rs", 4, 1, "hint", "consider this", null, null)],
        dirty: dirty, latest: latest, files: 2);

    [Fact]
    public void TheFrameStatesTotalsTopFilesSamplesFreshnessAndTheToolCall()
    {
        var content = ProjectDiagnosticsFrames.Content(Typical(), null);
        Assert.Equal("""
            [Harness project diagnostics]
            Project analysis of commit 0123456789ab, 2026-10-28 14:03 UTC: 2 errors, 1 warning, 1 hint in 2 files.
            Top files: src/main.rs (2 errors); src/lib.rs (1 warning, 1 hint).
            Examples:
            - src/main.rs:10:5 error [rustc E0308]: mismatched types
            - src/main.rs:12:1 error [rustc]: unresolved import
            - src/lib.rs:3:9 warning [clippy unused_variables]: unused variable: `x`
            - src/lib.rs:4:1 hint: consider this
            Details: call diagnostics with scope "project" (optional path, severity, limit; cursor for the next page; refresh: true re-analyses).
            [/Harness project diagnostics]
            """.ReplaceLineEndings("\n"), content);
    }

    [Fact]
    public void StalenessUncommittedChangesCoverageAndIncompleteChecksAreLabelled()
    {
        var stale = ProjectDiagnosticsFrames.Content(Typical(dirty: true, latest: "1111111111111111111111111111111111111111"), null)!;
        Assert.Contains("commit 0123456789ab with uncommitted changes, 2026-10-28 14:03 UTC", stale);
        Assert.Contains("\nFiles changed after this analysis, so it may be out of date.\n", stale);
        var lspOnly = ProjectDiagnosticsFrames.Content(State(new(1, 0, 0, 0), checks:
            [new("python", ProjectDiagnostics.LanguageServerCheck, "ok", ProjectDiagnosticCoverage.OpenFiles, true, false)], files: 1), null)!;
        Assert.Contains("\nCoverage: only the files the language servers have open; no whole-project check ran.\n", lspOnly);
        var incomplete = ProjectDiagnosticsFrames.Content(State(new(1, 0, 0, 0), checks:
            [new("rust", "clippy", "timeout", ProjectDiagnosticCoverage.Root, false, false), new("go", "vet", "failed", null, true, false)], files: 1), null)!;
        Assert.Contains("\nNot current: rust/clippy (timeout, earlier results), go/vet (failed).\n", incomplete);
    }

    [Fact]
    public void TheFrameAppearsOnlyWhenTheSummaryChangedAndNotForNothing()
    {
        Assert.Null(ProjectDiagnosticsFrames.Content(null, null)); // nothing analysed yet
        var typical = Typical();
        var content = ProjectDiagnosticsFrames.Content(typical, null);
        Assert.NotNull(content);
        Assert.Null(ProjectDiagnosticsFrames.Content(typical, typical.Key)); // unchanged since the window saw it
        // The key covers the problems, not the analysed commit or time: a new commit with the same problems is no change.
        var moved = typical with { Summary = typical.Summary with { Commit = new string('a', 40), AnalyzedAt = At.AddHours(1) } };
        Assert.Equal(typical.Key, ProjectDiagnosticsStore.SummaryKey(moved.Summary));
        var changed = State(new(3, 1, 0, 1), typical.Summary.TopFiles, typical.Summary.Samples, files: 2);
        Assert.NotEqual(typical.Key, changed.Key);
        Assert.NotNull(ProjectDiagnosticsFrames.Content(changed, typical.Key));
        // No problems: nothing for a window that was never told about any; a short all-clear after it was.
        var clean = State(new(0, 0, 0, 0));
        Assert.Null(ProjectDiagnosticsFrames.Content(clean, null));
        Assert.Equal("""
            [Harness project diagnostics]
            Project analysis of commit 0123456789ab, 2026-10-28 14:03 UTC: no problems found.
            [/Harness project diagnostics]
            """.ReplaceLineEndings("\n"), ProjectDiagnosticsFrames.Content(clean, typical.Key));
    }

    [Fact]
    public void TheFrameStaysWithinItsByteBoundWithHugeInputs()
    {
        var path = string.Concat(Enumerable.Repeat("ü/", 400)) + "x.rs";
        var message = string.Concat(Enumerable.Repeat("€", 500));
        var state = State(new(99_999, 99_999, 99_999, 99_999),
            Enumerable.Range(0, 5).Select(index => new SummaryFile(path + index, 9_999, 9_999, 9_999, 9_999)).ToArray(),
            Enumerable.Range(0, 5).Select(index => new SummaryItem(path + index, 1_000_000, 1_000_000, "error", message, new string('s', 100), new string('c', 100))).ToArray(),
            Enumerable.Range(0, 40).Select(index => new SummaryCheck("pack" + index, "check-with-a-long-name-" + index, "failed", null, false, true)).ToArray(),
            dirty: true, latest: new string('1', 40), files: 99_999);
        var content = ProjectDiagnosticsFrames.Content(state, null)!;
        Assert.True(Encoding.UTF8.GetByteCount(content) <= ProjectDiagnosticsFrames.MaximumContentBytes, $"{Encoding.UTF8.GetByteCount(content)} bytes");
        Assert.StartsWith(ProjectDiagnosticsFrames.BlockOpen + "\n", content);
        Assert.EndsWith(ProjectDiagnosticsFrames.DetailsLine + "\n" + ProjectDiagnosticsFrames.BlockClose, content);
        Assert.Contains("Not current: ", content);
    }

    [Fact]
    public void TheFrameIsARuntimeFrameAtTheTurnInputNotTheSystemPrompt()
    {
        var anchor = Guid.NewGuid();
        var user = HarnessMessage.User("Fix the build").WithSource(anchor);
        var content = ProjectDiagnosticsFrames.Content(Typical(), null)!;
        RuntimeStatusFrame coding = new(anchor, false, "[plan notice]", RuntimeFrameKind.Coding, "plan");
        RuntimeStatusFrame problems = new(anchor, false, content, RuntimeFrameKind.ProjectDiagnostics, Typical().Key);
        // Recorded after the coding notice, so it wraps it; reloading reproduces the same bytes.
        var live = RuntimeStatusFrames.ProjectInstructionsOnly(RuntimeStatusFrames.ProjectInstructionsOnly([user], [coding]), [problems]);
        var reloaded = RuntimeStatusFrames.ProjectInstructionsOnly([user], [coding, problems]);
        Assert.Equal(content + "\n\n[plan notice]\n\nFix the build", live[0].Content);
        Assert.Equal(live[0].Content, reloaded[0].Content);
        Assert.DoesNotContain(ProjectDiagnosticsFrames.BlockOpen, CodingOverlay.EffectiveSystemPrompt("prompt", false,
            new("Project", "harness/x-1", "main", Guid.NewGuid(), false)));
    }

    private static ProjectCheckResult Result(string status = "ok", IReadOnlyList<ProjectCheckItem>? items = null, ProjectCheckTotals? totals = null,
        IReadOnlyList<string>? checkedPaths = null, bool truncated = false) =>
        new("rust", "clippy", status, 1_234, 3, truncated, totals ?? new(1, 1, 0, 0),
            items ?? [new("src/a.rs", 1, 2, "error", "bad", "clippy", "E1"), new("src/b.rs", 3, 0, "warning", "meh", "", "")], "note",
            ScopedPaths: checkedPaths);

    [Fact]
    public void ProjectCheckRepliesAreValidatedAtTheBoundary()
    {
        var ok = ProjectCheckReplies.Validate(Result(), scopedRun: false);
        Assert.Equal("ok", ok.Status);
        Assert.Equal(ProjectDiagnosticCoverage.Root, ok.Results!.Coverage);
        Assert.Null(ok.Results.ReplacePaths);
        Assert.False(ok.Results.Truncated);
        Assert.Equal([0, 1], ok.Results.Items.Select(item => item.Severity));
        Assert.Null(ok.Results.Items[1].Code); // empty labels are absent
        Assert.Equal(new LanguageDiagnosticTotals(1, 1, 0, 0), ok.Results.Totals);

        Assert.True(ProjectCheckReplies.Validate(Result(totals: new(5, 1, 0, 0)), false).Results!.Truncated); // more counted than listed
        var info = ProjectCheckReplies.Validate(Result(items: [new("a.py", 1, 1, "info", "i", "", null)], totals: new(0, 0, 1, 0)), false);
        Assert.Equal(2, info.Results!.Items[0].Severity);

        var scoped = ProjectCheckReplies.Validate(Result(checkedPaths: ["src/a.rs", "src/gone.rs"]), scopedRun: true);
        Assert.Equal(ProjectDiagnosticCoverage.Files, scoped.Results!.Coverage);
        Assert.Equal(["src/a.rs", "src/gone.rs", "src/b.rs"], scoped.Results.ReplacePaths);

        Assert.True(ProjectCheckReplies.Validate(Result("skipped"), scopedRun: true).AdvanceIdentity);
        Assert.False(ProjectCheckReplies.Validate(Result("skipped"), scopedRun: false).AdvanceIdentity);
        // Skipped because the root has nothing for the check: earlier results go instead of moving to the new tree.
        Assert.False(ProjectCheckReplies.Validate(Result("skipped"), scopedRun: true).NotApplicable);
        Assert.True(ProjectCheckReplies.Validate(Result("skipped"), scopedRun: false).NotApplicable);
        var unmarked = ProjectCheckReplies.Validate(Result("skipped") with { AnalyzedFiles = 0 }, scopedRun: true);
        Assert.Equal((false, true), (unmarked.AdvanceIdentity, unmarked.NotApplicable));
        var timeout = ProjectCheckReplies.Validate(Result("timeout"), false);
        Assert.Equal(("timeout", "note"), (timeout.Status, timeout.Message));
        Assert.Null(timeout.Results);

        foreach (var (broken, problem) in new (ProjectCheckResult, string)[]
                 {
                     (Result("done"), "unknown status"),
                     (Result(items: [new("../x.rs", 1, 1, "error", "m", "", null)]), "safe root-relative"),
                     (Result(items: [new("/abs.rs", 1, 1, "error", "m", "", null)]), "safe root-relative"),
                     (Result(items: [new("a.rs", 1, 1, "fatal", "m", "", null)]), "unknown severity"),
                     (Result(items: [new("a.rs", -1, 1, "error", "m", "", null)]), "negative position"),
                     (Result(items: [new("a.rs", 1, 1, "error", new string('m', 501), "", null)]), "longer than 500"),
                     (Result(items: [new("a.rs", 1, 1, "error", "", "", null)]), "empty"),
                     (Result(items: [new("a.rs", 1, 1, "error", "m", new string('s', 101), null)]), "source or code"),
                     (Result(totals: new(0, 0, 0, 0)), "totals count fewer"),
                     (Result(totals: new(-1, 1, 0, 0)), "negative totals"),
                     (Result(checkedPaths: ["a/../../b"]), "checked path"),
                     (Result(items: Enumerable.Range(0, 2_001).Select(index => new ProjectCheckItem("a.rs", index, 1, "error", "m", "", null)).ToArray(),
                         totals: new(2_001, 0, 0, 0)), "more than 2000 items"),
                 })
        {
            var outcome = ProjectCheckReplies.Validate(broken, false);
            Assert.Equal("failed", outcome.Status);
            Assert.Null(outcome.Results); // the previous results are kept, never a repaired list
            Assert.Contains(problem, outcome.Message);
        }
    }

    [Fact]
    public void LanguageServerListingsBecomeAnOpenFilesPseudoCheck()
    {
        var reply = new LanguageDiagnosticsReply(LanguageStatus.Ok, null,
            [new("src/a.py", [new("error", 3, 1, "undefined name", "Pyright", null), new("information", 4, 2, "", "Ruff", "F401")], true)], 1, false);
        var outcome = ProjectCheckReplies.FromLanguageServer("python", reply, null, 7)!;
        Assert.Equal((ProjectDiagnostics.LanguageServerCheck, "ok", ProjectDiagnosticCoverage.OpenFiles), (outcome.Check, outcome.Status, outcome.Results!.Coverage));
        Assert.Equal(new LanguageDiagnosticTotals(1, 0, 1, 0), outcome.Results.Totals);
        Assert.Equal("(no message)", outcome.Results.Items[1].Message);
        // No running server has analysed anything: earlier results are kept, nothing replaces them.
        Assert.Null(ProjectCheckReplies.FromLanguageServer("python", reply with { Files = [] }, null, 1));
        Assert.Equal("unavailable", ProjectCheckReplies.FromLanguageServer("python", null, "down", 1)!.Status);
        Assert.Equal("failed", ProjectCheckReplies.FromLanguageServer("python", reply with { Files = [new("../x", [], true)] }, null, 1)!.Status);
    }

    [Theory]
    [InlineData("{\"scope\":\"project\"}", "project", null, false)]
    [InlineData("{\"scope\":\"project\",\"path\":\"src\",\"severity\":\"error\",\"limit\":5,\"cursor\":\"abc\",\"refresh\":true}", "project", "abc", true)]
    [InlineData("{\"scope\":\"file\",\"path\":\"a.py\"}", "file", null, false)]
    public void ProjectScopeArgumentsParse(string json, string scope, string? cursor, bool refresh)
    {
        Assert.True(LanguageTools.TryParseDiagnosticsArguments(json, out var arguments, out var error), error);
        Assert.Equal((scope, cursor, refresh), (arguments!.Scope, arguments.Cursor, arguments.Refresh));
    }

    [Theory]
    [InlineData("{\"scope\":\"workspace\"}", "scope must be file or project")]
    [InlineData("{\"cursor\":\"abc\"}", "valid only with scope project")]
    [InlineData("{\"scope\":\"file\",\"refresh\":true}", "valid only with scope project")]
    [InlineData("{\"scope\":\"project\",\"refresh\":\"yes\"}", "refresh must be true or false")]
    public void InvalidProjectScopeArgumentsAreRefused(string json, string problem)
    {
        Assert.False(LanguageTools.TryParseDiagnosticsArguments(json, out _, out var error));
        Assert.Contains(problem, error);
        Assert.EndsWith("Nothing was run.", error);
    }

    [Fact]
    public void TheToolAdvertisesProjectScopeInItsOneSchema()
    {
        var schema = LanguageTools.DiagnosticsToolDefinition.InputSchema.GetProperty("properties");
        Assert.Equal(["file", "project"], schema.GetProperty("scope").GetProperty("enum").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal("boolean", schema.GetProperty("refresh").GetProperty("type").GetString());
        Assert.Contains("scope project returns Harness's cached whole-project analysis", LanguageTools.DiagnosticsToolDefinition.Description);
    }

    [Fact]
    public void CursorsRoundTripAndRejectAnythingElse()
    {
        var cursor = new ProjectDiagnosticsCursor(7, "src/ü b.rs", 12, 0, 99);
        Assert.Equal(cursor, ProjectDiagnosticsCursor.Decode(cursor.Encode()));
        Assert.DoesNotContain('=', cursor.Encode());
        foreach (var bad in new[] { "", "!!!", Convert.ToBase64String(Encoding.UTF8.GetBytes("7\n1\n1\n1\n../x")),
                     Convert.ToBase64String(Encoding.UTF8.GetBytes("-7\n1\n1\n1\nx")), Convert.ToBase64String(Encoding.UTF8.GetBytes("7\n1\n1\nx")),
                     new string('a', 3_000) })
            Assert.Null(ProjectDiagnosticsCursor.Decode(bad));
    }

    [Fact]
    public void ThePackSetKeyChangesWithAnyPackVersionOrManifest()
    {
        var a = Pack("alpha", "1");
        var b = Pack("beta", "1");
        Assert.Equal(ProjectAnalysisExecutor.PacksKey([a, b]), ProjectAnalysisExecutor.PacksKey([b, a]));
        Assert.NotEqual(ProjectAnalysisExecutor.PacksKey([a, b]), ProjectAnalysisExecutor.PacksKey([a, Pack("beta", "2")]));
        Assert.NotEqual(ProjectAnalysisExecutor.PacksKey([a]), ProjectAnalysisExecutor.PacksKey([a, b]));
        Assert.Matches("^[0-9a-f]{64}$", ProjectAnalysisExecutor.PacksKey([a]));
    }

    internal static InstalledLanguagePack Pack(string id, string version) =>
        new(LanguagePackManifest.Parse(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(LanguagePackTestKit.Manifest(id, version))), "/nonexistent");
}
