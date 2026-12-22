using System.Text;
using Xunit;

namespace Harness.Server.Tests;

// Every parser against output captured from the real tools on seeded fixtures
// (Fixtures/project-checks; provenance in Fixtures/README.md).
public sealed class LanguagePackCheckOutputsTests
{
    private static byte[] Sample(string name) =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "project-checks", name));

    private static LanguagePackCheckOutputs.Parsed Parse(string output, string sample, string root, bool complete = true) =>
        LanguagePackCheckOutputs.Parse(output, Sample(sample), complete, root, "check");

    private static (string, int, int, string, string?, string) Shape(ProjectCheckItem item) =>
        (item.Path, item.Line, item.Column, item.Severity, item.Code, item.Source);

    [Fact]
    public void ClangTidyGccLinesKeepFindingsAndDropNotes()
    {
        var parsed = Parse(LanguagePackCheckOutputs.Gcc, "clang-tidy.txt", "/tmp/pcfx/c");
        var item = Assert.Single(parsed.Items);
        Assert.Equal(("main.c", 7, 12, "warning", "clang-analyzer-core.NullDereference", "check"), Shape(item));
        Assert.Equal("Dereference of null pointer (loaded from variable 'pointer')", item.Message);
        Assert.False(parsed.Malformed);
    }

    // clang-tidy prints a compile command's spelling relative to its entry's directory (build/): read
    // from the root those paths leave the worktree; read from the entry directory they are the files.
    [Fact]
    public void ClangTidyPathsOfABuildDirectoryEntryAreResolvedFromThatDirectory()
    {
        var fromRoot = Parse(LanguagePackCheckOutputs.Gcc, "clang-tidy-build-directory.txt", "/w/root");
        Assert.Equal((0, 4), (fromRoot.Items.Count, fromRoot.OutsideRoot));
        var parsed = LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.Gcc, Sample("clang-tidy-build-directory.txt"), true, "/w/root",
            "check", relativeBase: "build");
        Assert.Equal(
            [
                ("include/util.h", 1, 36, "warning", "bugprone-integer-division", "check"),
                ("include/util.h", 3, 19, "warning", "misc-definitions-in-headers", "check"),
                ("src/x.cpp", 2, 20, "warning", "clang-analyzer-deadcode.DeadStores", "check"),
                ("src/x.cpp", 2, 26, "warning", "clang-analyzer-core.DivideZero", "check")
            ],
            parsed.Items.Select(Shape));
        Assert.Equal(0, parsed.OutsideRoot);
    }

    [Fact]
    public void CargoJsonReadsPrimarySpansDeduplicatesTargetsAndNamesClippy()
    {
        var parsed = Parse(LanguagePackCheckOutputs.CargoJson, "cargo.jsonl", "/tmp/pcfx/rs");
        Assert.Equal(
            [("src/main.rs", 6, 9, "warning", "unused_variables", "rustc"), ("src/main.rs", 2, 5, "warning", "clippy::needless_return", "clippy")],
            parsed.Items.Select(Shape));
        var errors = Parse(LanguagePackCheckOutputs.CargoJson, "cargo-error.jsonl", "/tmp/pcfx/rs");
        Assert.Contains(errors.Items, item => item is { Severity: "error", Code: "E0308", Path: "src/main.rs", Line: 6 });
        Assert.Contains(101, LanguagePackCheckOutputs.FindingsExitCodes(LanguagePackCheckOutputs.CargoJson));
    }

    [Fact]
    public void GoVetJsonOnStandardOutputAndCompileErrorsOnStandardError()
    {
        Assert.True(LanguagePackCheckOutputs.ReadsStandardError(LanguagePackCheckOutputs.GoVetJson));
        var parsed = LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.GoVetJson, Sample("go-vet.stdout"), true, "/src", "check",
            Sample("go-vet.stderr"));
        Assert.Equal([("main.go", 7, 20, "warning", "printf", "go vet"), ("util/util.go", 4, 9, "error", "compile", "go")],
            parsed.Items.Select(Shape));
        Assert.Equal("fmt.Printf format %d has arg name of wrong type string", parsed.Items[0].Message);
        Assert.Equal("undefined: undefinedValue", parsed.Items[1].Message);
        // Both streams interleaved in one capture read the same.
        var interleaved = LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.GoVetJson,
            [.. Sample("go-vet.stderr"), .. Sample("go-vet.stdout")], true, "/src", "check");
        Assert.Equal(parsed.Items.Reverse(), interleaved.Items);
    }

    [Fact]
    public void StaticcheckFindingsAreWarningsAndCompileFailuresAreLocatedErrors()
    {
        var parsed = Parse(LanguagePackCheckOutputs.StaticcheckJson, "staticcheck.jsonl", "/src");
        Assert.Equal(
            [("util/util.go", 4, 9, "error", "compile", "staticcheck"), ("main.go", 7, 13, "warning", "SA5009", "staticcheck"),
             ("main.go", 11, 5, "warning", "SA4000", "staticcheck")],
            parsed.Items.Select(Shape));
    }

    [Fact]
    public void RuffJson()
    {
        var parsed = Parse(LanguagePackCheckOutputs.RuffJson, "ruff.json", "/tmp/pcfx/py");
        Assert.Equal(
            [("app.py", 1, 8, "warning", "F401", "ruff"), ("app.py", 6, 24, "warning", "F821", "ruff"), ("app.py", 7, 5, "warning", "E722", "ruff")],
            parsed.Items.Select(Shape));
        Assert.Equal("`os` imported but unused", parsed.Items[0].Message);
    }

    [Fact]
    public void EslintJsonCountsFilesAndMapsSeveritiesAndFatalParses()
    {
        var parsed = Parse(LanguagePackCheckOutputs.EslintJson, "eslint.json", "/tmp/pcfx/eslint");
        Assert.Equal(2, parsed.AnalysedFiles);
        Assert.Equal(
            [("src/main.js", 1, 7, "error", "no-unused-vars", "eslint"), ("src/main.js", 3, 13, "warning", "eqeqeq", "eslint"),
             ("src/main.js", 3, 29, "error", "no-undef", "eslint")],
            parsed.Items.Select(Shape));
        var fatal = Parse(LanguagePackCheckOutputs.EslintJson, "eslint-fatal.json", "/tmp/pcfx/eslint");
        Assert.Contains(fatal.Items, item => item is { Path: "src/broken.js", Severity: "error", Code: null });
    }

    [Fact]
    public void ShellcheckJson1()
    {
        var parsed = Parse(LanguagePackCheckOutputs.ShellcheckJson1, "shellcheck.json", "/tmp/pcfx/sh");
        Assert.Equal(
            [("run.sh", 3, 1, "warning", "SC2164", "shellcheck"), ("run.sh", 4, 8, "warning", "SC2115", "shellcheck"),
             ("run.sh", 4, 8, "info", "SC2086", "shellcheck")],
            parsed.Items.Select(Shape));
    }

    [Fact]
    public void TscPrettyFalse()
    {
        var parsed = Parse(LanguagePackCheckOutputs.Tsc, "tsc.txt", "/tmp/pcfx/ts");
        Assert.Equal([("src/main.ts", 5, 33, "error", "2345", "tsc"), ("src/main.ts", 6, 14, "error", "2322", "tsc")],
            parsed.Items.Select(Shape));
        var chained = LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.Tsc,
            "a.ts(1,1): error TS2322: Type 'A' is not assignable to type 'B'.\n  Property 'x' is missing.\n"u8.ToArray(), true, "/r", "tsc");
        Assert.Equal("Type 'A' is not assignable to type 'B'. Property 'x' is missing.", Assert.Single(chained.Items).Message);
        // Parentheses belong to the path up to the position.
        var grouped = LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.Tsc,
            "app/(shop)/page (2).tsx(3,7): error TS2304: Cannot find name 'f(1,2)'.\n"u8.ToArray(), true, "/r", "tsc");
        Assert.Equal(("app/(shop)/page (2).tsx", 3, 7, "error", "2304", "tsc"), Shape(Assert.Single(grouped.Items)));
    }

    [Fact]
    public void AMessageCutInsideASurrogatePairKeepsTheFindings()
    {
        var parsed = LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.EslintJson,
            """[{"filePath":"/r/a.js","messages":[{"ruleId":"r","severity":2,"message":"cut \ud83d","line":1,"column":2}]}]"""u8.ToArray(), true, "/r", "eslint");
        Assert.False(parsed.Malformed);
        Assert.Equal("cut \uFFFD", Assert.Single(parsed.Items).Message);
    }

    [Theory]
    [InlineData("ruff-json", "ruff.json", "/tmp/pcfx/py")]
    [InlineData("eslint-json", "eslint.json", "/tmp/pcfx/eslint")]
    [InlineData("shellcheck-json1", "shellcheck.json", "/tmp/pcfx/sh")]
    [InlineData("cargo-json", "cargo.jsonl", "/tmp/pcfx/rs")]
    [InlineData("staticcheck-json", "staticcheck.jsonl", "/src")]
    [InlineData("go-vet-json", "go-vet.stdout", "/src")]
    [InlineData("gcc", "clang-tidy.txt", "/tmp/pcfx/c")]
    public void ACutCaptureYieldsEveryCompleteFindingBeforeTheCut(string output, string sample, string root)
    {
        var whole = Parse(output, sample, root).Items;
        var bytes = Sample(sample);
        for (var cut = 0; cut < bytes.Length; cut += Math.Max(1, bytes.Length / 97))
        {
            var prefix = LanguagePackCheckOutputs.Parse(output, bytes[..cut], complete: false, root, "check");
            Assert.False(prefix.Malformed, $"{sample} cut at {cut}");
            Assert.Equal(whole.Take(prefix.Items.Count), prefix.Items);
        }
    }

    [Fact]
    public void MalformedCompleteOutputIsReportedAndPathsOutsideTheRootAreCounted()
    {
        Assert.True(LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.RuffJson, "[{"u8.ToArray(), true, "/r", "ruff").Malformed);
        Assert.True(LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.ShellcheckJson1, "{\"x\":1}"u8.ToArray(), true, "/r", "sc").Malformed);
        var parsed = LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.Gcc,
            Encoding.UTF8.GetBytes("/usr/include/x.h:1:2: warning: outside\n../up.c:1:1: error: escapes\n/r/in.c:3:4: error: inside [e]\n"),
            true, "/r", "gcc");
        Assert.Equal(2, parsed.OutsideRoot);
        Assert.Equal(("in.c", 3, 4, "error", "e", "gcc"), Shape(Assert.Single(parsed.Items)));
        var clipped = LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.Gcc,
            Encoding.UTF8.GetBytes($"a.c:1:1: warning: {new string('m', 900)}\n"), true, "/r", "gcc");
        Assert.Equal(ProjectCheckItem.MaximumMessageCharacters, Assert.Single(clipped.Items).Message.Length);
    }

    // The parsers' bounds are the cache's: a parsed finding never makes the view refuse a whole result
    // (a long path or code, a surrogate pair at the message cut, NUL in tool text).
    [Fact]
    public void ParsedFindingsFitTheProjectDiagnosticsContract()
    {
        var path = string.Join('/', Enumerable.Repeat(new string('d', 99), 6)) + "/a.c";
        var message = new string('m', ProjectCheckItem.MaximumMessageCharacters - 2) + "\U0001F600\U0001F600 tail";
        var code = new string('c', 120);
        var parsed = LanguagePackCheckOutputs.Parse(LanguagePackCheckOutputs.Gcc,
            Encoding.UTF8.GetBytes($"{path}:1:1: warning: {message} [{code}]\nb.c:2:1: error: nul\0inside\n"), true, "/r", "clang-tidy");
        Assert.False(parsed.Malformed);
        Assert.Equal(2, parsed.Items.Count);
        var cut = parsed.Items[0];
        Assert.Equal((path, ProjectCheckItem.MaximumLabelCharacters), (cut.Path, cut.Code!.Length));
        Assert.EndsWith("m…", cut.Message);
        Assert.Equal("nul\uFFFDinside", parsed.Items[1].Message);
        var result = new ProjectCheckResult("c-cpp", "clang-tidy", "ok", 1, null, false, ProjectCheckTotals.Of(parsed.Items), parsed.Items);
        var outcome = ProjectCheckReplies.Validate(result, scopedRun: false);
        Assert.Equal(("ok", 2), (outcome.Status, outcome.Results!.Items.Count));
    }

    [Theory]
    [InlineData("/r", "/r/a/b.c", "a/b.c")]
    [InlineData("/r", "./a/./b.c", "a/b.c")]
    [InlineData("/r", "file:///r/a%20b.c", "a b.c")]
    [InlineData("/r", "/rx/a.c", null)]
    [InlineData("/r", "a/../../b.c", null)]
    [InlineData("/r", "", null)]
    public void RootRelativePaths(string root, string path, string? expected) =>
        Assert.Equal(expected, LanguagePackCheckOutputs.RootRelative(root, path));

    [Theory]
    [InlineData("build", "../src/x.cpp", "src/x.cpp")]
    [InlineData("build/sub", "../../include/a.h", "include/a.h")]
    [InlineData("", "src/./x.cpp", "src/x.cpp")]
    [InlineData("build", "/r/build/../src/x.cpp", "src/x.cpp")]
    [InlineData("build", "../../x.cpp", null)]
    [InlineData("build", "/r/../x.cpp", null)]
    [InlineData("build", "..", null)]
    [InlineData("build", "/usr/include/stdio.h", null)]
    public void RelativePathsOfAnEntryDirectoryStayInsideTheRoot(string relativeBase, string path, string? expected) =>
        Assert.Equal(expected, LanguagePackCheckOutputs.RootRelative("/r", path, relativeBase));
}
