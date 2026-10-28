using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// file_edit match tiers, edits[] atomicity, replace_all and their interplay with the
// revision lock. Every case drives the real parser or EditAsync on a temporary workspace
// and checks the exact bytes on disk.
public sealed class FileEditMatchingTests : IDisposable
{
    private readonly string _workspace = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "harness-file-edit-matching", Guid.NewGuid().ToString("N"));

    public FileEditMatchingTests() => Directory.CreateDirectory(_workspace);

    [Fact]
    public void ViewOccurrencesRejectedAtGroupBoundariesCostLinearWork()
    {
        // Every position of the typographic view is an occurrence of the dots, and every one is
        // rejected (a 4,001-dot match cannot end on a "…" boundary): re-searching after each
        // rejection took 10.5 s here; the occurrence scan is linear.
        var text = new string('\u2026', 1_000_000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var match = FileEditMatcher.Find(text, new string('.', 4_001), TestContext.Current.CancellationToken);
        Assert.Equal(FileEditMatcher.Outcome.Missing, match.Outcome);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
        // Aligned occurrences are still found, counted and mapped back to the original text.
        var aligned = FileEditMatcher.Find("a\u2026\u2026b\u2026", "...b...");
        Assert.Equal((FileEditMatcher.Outcome.Unique, FileEditMatcher.Tier.Typographic, 2, 5), (aligned.Outcome, aligned.Tier, aligned.Start, aligned.End));
        Assert.Equal(FileEditMatcher.Outcome.Ambiguous, FileEditMatcher.Find("\u2026 \u2026", "...").Outcome);
    }

    [Fact]
    public async Task CrLfFileAcceptsLfOldTextAndKeepsCrLfBomAndMissingFinalNewline()
    {
        var original = Bytes("\ufeffusing A;\r\nclass C\r\n{\r\n    int x = 1;\r\n}");
        await File.WriteAllBytesAsync(Path("c.cs"), original);

        var result = await Edit("c.cs", "class C\n{\n    int x = 1;", "class C\n{\n    int x = 2;\n    int y = 3;");

        Assert.Equal(("success", "edited", "line_endings"), (result.Outcome, result.Code, result.Match));
        Assert.Equal(Bytes("\ufeffusing A;\r\nclass C\r\n{\r\n    int x = 2;\r\n    int y = 3;\r\n}"),
            await File.ReadAllBytesAsync(Path("c.cs")));
    }

    [Fact]
    public async Task LineEndingTierLeavesOtherLineEndingsOfAMixedFileUntouched()
    {
        await File.WriteAllBytesAsync(Path("m.txt"), Bytes("a\nb\r\nc\r\nd\n"));

        var result = await Edit("m.txt", "b\nc\n", "B\nC\n");

        Assert.Equal("line_endings", result.Match);
        Assert.Equal(Bytes("a\nB\r\nC\r\nd\n"), await File.ReadAllBytesAsync(Path("m.txt")));
    }

    [Fact]
    public async Task LfFileAcceptsCrLfOldTextAndWritesLf()
    {
        await File.WriteAllBytesAsync(Path("lf.txt"), Bytes("one\ntwo\nthree\n"));

        var result = await Edit("lf.txt", "one\r\ntwo\r\n", "1\r\n2\r\n");

        Assert.Equal("line_endings", result.Match);
        Assert.Equal(Bytes("1\n2\nthree\n"), await File.ReadAllBytesAsync(Path("lf.txt")));
    }

    [Fact]
    public async Task TypographicTierMatchesQuotesDashesSpacesAndEllipsisButWritesNewTextAsGiven()
    {
        await File.WriteAllBytesAsync(Path("t.md"), Bytes("Say \u201chello\u201d \u2014 it\u2019s\u00a0fine\u2026 ok\n"));

        var result = await Edit("t.md", "\"hello\" - it's fine...", "\u201cbye\u201d");

        Assert.Equal(("success", "typographic"), (result.Outcome, result.Match));
        Assert.Equal(Bytes("Say \u201cbye\u201d ok\n"), await File.ReadAllBytesAsync(Path("t.md")));
    }

    [Fact]
    public async Task TypographicMatchesNeverStartOrEndInsideAnExpandedEllipsis()
    {
        await File.WriteAllBytesAsync(Path("e.txt"), Bytes("wait\u2026\n"));

        var partial = await Edit("e.txt", "wait..", "x");

        Assert.Equal(("conflict", "missing_match"), (partial.Outcome, partial.Code));
        Assert.Equal(Bytes("wait\u2026\n"), await File.ReadAllBytesAsync(Path("e.txt")));
    }

    [Fact]
    public async Task TrailingWhitespaceTierIgnoresLineEndSpacesAndReplacesTheWholeMatchedLines()
    {
        await File.WriteAllBytesAsync(Path("w.py"), Bytes("def f():  \n\treturn 1\t\nprint(f())\n"));

        var result = await Edit("w.py", "def f():\n\treturn 1  ", "def f():\n\treturn 2");

        Assert.Equal("trailing_whitespace", result.Match);
        Assert.Equal(Bytes("def f():\n\treturn 2\nprint(f())\n"), await File.ReadAllBytesAsync(Path("w.py")));
    }

    [Fact]
    public async Task TrailingWhitespaceAfterALeadingEmptyLineIsStillFound()
    {
        await File.WriteAllBytesAsync(Path("lead.txt"), Bytes("\nfoo  \nbar\n"));

        var result = await Edit("lead.txt", "foo\nbar", "baz");

        Assert.Equal(("success", "trailing_whitespace"), (result.Outcome, result.Match));
        Assert.Equal(Bytes("\nbaz\n"), await File.ReadAllBytesAsync(Path("lead.txt")));
    }

    [Fact]
    public async Task TrailingWhitespaceInOldTextOnlyMatchesAtALineEnd()
    {
        await File.WriteAllBytesAsync(Path("w.txt"), Bytes("foo bar\n"));

        var result = await Edit("w.txt", "foo  ", "baz");

        Assert.Equal("missing_match", result.Code);
        Assert.Equal(Bytes("foo bar\n"), await File.ReadAllBytesAsync(Path("w.txt")));
    }

    [Fact]
    public async Task ALineEndMatchIsFoundWithoutRejectingEveryEarlierCandidate()
    {
        // Every offset of the long run matches the trimmed old_text, but only the last one ends a
        // line. Rejecting candidates one by one took tens of seconds here (O(file × old_text)).
        var run = new string('a', 2_000_000);
        await File.WriteAllBytesAsync(Path("long.txt"), Bytes(run + "\nend\n"));
        var started = System.Diagnostics.Stopwatch.StartNew();

        var result = await Edit("long.txt", new string('a', 20_000) + " ", "b");

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(5), $"matching took {started.Elapsed}");
        Assert.Equal(("success", "trailing_whitespace"), (result.Outcome, result.Match));
        Assert.Equal(Bytes(new string('a', 2_000_000 - 20_000) + "b\nend\n"), await File.ReadAllBytesAsync(Path("long.txt")));
    }

    [Fact]
    public void MatchingObservesCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => FileEditMatcher.Find("foo  \nbar\n", "foo \nbar", cancelled.Token));
    }

    [Theory]
    [InlineData("x foo\tbar\nfoo", "foo ", 10)]
    [InlineData("foo\nfoo\tbar\n", "foo ", 0)]
    public void ALineEndMatchMayEndTheTextOrALine(string text, string oldText, int start)
    {
        var match = FileEditMatcher.Find(text, oldText);
        Assert.Equal((FileEditMatcher.Outcome.Unique, FileEditMatcher.Tier.TrailingWhitespace, start),
            (match.Outcome, match.Tier, match.Start));
    }

    [Fact]
    public async Task InteriorWhitespaceAndIndentationAreStillNeverMatched()
    {
        await File.WriteAllBytesAsync(Path("i.py"), Bytes("if x:\n        y()\n"));

        var result = await Edit("i.py", "if x:\n    y()", "if x:\n    z()");

        Assert.Equal("missing_match", result.Code);
        Assert.Contains("only when whitespace and line endings are ignored", result.Hint, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a\r\nx\r\na\r\nx\r\n", "a\nx", "line_endings", "lines 1, 3")]
    [InlineData("\u201cq\u201d\n\u201cq\u201d\n", "\"q\"", "typographic", "lines 1, 2")]
    [InlineData("k  \nv\nk \nv\n", "k\nv", "trailing_whitespace", "lines 1, 3")]
    public async Task AmbiguityAtALooserTierFailsWithLinesAndNeverFallsThrough(
        string content, string oldText, string tier, string lines)
    {
        await File.WriteAllBytesAsync(Path("amb.txt"), Bytes(content));

        var result = await Edit("amb.txt", oldText, "changed");

        Assert.Equal(("conflict", "duplicate_match", tier), (result.Outcome, result.Code, result.Match));
        Assert.Contains("does not occur exactly", result.Error, StringComparison.Ordinal);
        Assert.Contains("2 times", result.Error, StringComparison.Ordinal);
        Assert.Contains(lines, result.Error, StringComparison.Ordinal);
        Assert.NotNull(result.Hint);
        Assert.Equal(Bytes(content), await File.ReadAllBytesAsync(Path("amb.txt")));
    }

    [Fact]
    public async Task TheFirstAmbiguousTierIsReportedAndEndsTheSearch()
    {
        await File.WriteAllBytesAsync(Path("stop.txt"), Bytes("a\r\nb\r\na\r\nb\r\n"));

        var result = await Edit("stop.txt", "a\nb", "z");

        Assert.Equal(("duplicate_match", "line_endings"), (result.Code, result.Match));
    }

    [Fact]
    public async Task ExactMatchStillWinsAndReportsExact()
    {
        await File.WriteAllBytesAsync(Path("x.txt"), Bytes("\u201cq\u201d \"q\"\n"));

        var result = await Edit("x.txt", "\"q\"", "Q");

        Assert.Equal("exact", result.Match);
        Assert.Equal(Bytes("\u201cq\u201d Q\n"), await File.ReadAllBytesAsync(Path("x.txt")));
    }

    [Fact]
    public async Task EditsApplyInOrderAtomicallyWithOneWriteAndPerEditOutcomes()
    {
        await File.WriteAllBytesAsync(Path("multi.txt"), Bytes("alpha\nbeta\ngamma\nbeta\n"));
        var arguments = Parse(new
        {
            path = "multi.txt",
            edits = new object[]
            {
                new { old_text = "alpha", new_text = "ALPHA" },
                new { old_text = "beta", new_text = "B", replace_all = true },
                new { old_text = "ALPHA\nB", new_text = "first" }
            }
        });

        var result = await FileTools.EditAsync(arguments, _workspace);

        Assert.Equal(("success", "edited"), (result.Outcome, result.Code));
        Assert.Equal(new[] { ("exact", 1), ("exact", 2), ("exact", 1) },
            result.Edits!.Select(edit => (edit.Match, edit.Replacements)));
        Assert.Equal(Bytes("first\ngamma\nB\n"), await File.ReadAllBytesAsync(Path("multi.txt")));
        Assert.Empty(Directory.EnumerateFiles(_workspace, ".*.tmp"));
    }

    [Fact]
    public async Task AFailingEditMidArrayWritesNothingAndNamesTheEdit()
    {
        var content = Bytes("one\ntwo\nthree\n");
        await File.WriteAllBytesAsync(Path("atomic.txt"), content);
        var arguments = Parse(new
        {
            path = "atomic.txt",
            edits = new object[]
            {
                new { old_text = "one", new_text = "1" },
                new { old_text = "missing", new_text = "x" },
                new { old_text = "three", new_text = "3" }
            }
        });

        var result = await FileTools.EditAsync(arguments, _workspace);

        Assert.Equal(("conflict", "missing_match", 1), (result.Outcome, result.Code, result.EditIndex));
        Assert.StartsWith("edits[1]: ", result.Error, StringComparison.Ordinal);
        Assert.Contains("no edit of this call was applied", result.Error, StringComparison.Ordinal);
        Assert.Equal(content, await File.ReadAllBytesAsync(Path("atomic.txt")));
        using var provider = JsonDocument.Parse(FileTools.ProviderContent(result));
        Assert.Equal(1, provider.RootElement.GetProperty("edit_index").GetInt32());
    }

    [Fact]
    public async Task ReplaceAllIsExactOnlyAndFailsLikeAMiss()
    {
        await File.WriteAllBytesAsync(Path("all.txt"), Bytes("x = \u201ca\u201d; y = \u201ca\u201d;\n"));

        var miss = await FileTools.EditAsync(
            new("all.txt", [new("\"a\"", "\"b\"", ReplaceAll: true)], null), _workspace);
        Assert.Equal(("conflict", "missing_match", null), (miss.Outcome, miss.Code, miss.Match));
        Assert.Contains("exact occurrences only", miss.Error, StringComparison.Ordinal);

        var hit = await FileTools.EditAsync(
            new("all.txt", [new("\u201ca\u201d", "'b'", ReplaceAll: true)], null), _workspace);
        Assert.Equal(("success", "exact"), (hit.Outcome, hit.Match));
        Assert.Equal(2, Assert.Single(hit.Edits!).Replacements);
        Assert.Equal(Bytes("x = 'b'; y = 'b';\n"), await File.ReadAllBytesAsync(Path("all.txt")));
    }

    [Fact]
    public async Task ReplaceAllReplacesNonOverlappingOccurrencesFromTheStart()
    {
        await File.WriteAllBytesAsync(Path("o.txt"), Bytes("aaaa"));

        var result = await FileTools.EditAsync(new("o.txt", [new("aa", "b", ReplaceAll: true)], null), _workspace);

        Assert.Equal(2, Assert.Single(result.Edits!).Replacements);
        Assert.Equal(Bytes("bb"), await File.ReadAllBytesAsync(Path("o.txt")));
    }

    [Fact]
    public async Task StrictShaLockRejectsBeforeAnyTierAndStaleRelocationReportsTheTier()
    {
        var content = Bytes("a\r\nb\r\n");
        await File.WriteAllBytesAsync(Path("sha.txt"), content);
        var stale = Sha(Bytes("older"));

        var strict = await FileTools.EditAsync(new("sha.txt", [new("a\nb", "c")], stale, RequireSha256Match: true), _workspace);
        Assert.Equal(("conflict", "stale_sha", "strict_revision"), (strict.Outcome, strict.Code, strict.Strategy));
        Assert.Equal(content, await File.ReadAllBytesAsync(Path("sha.txt")));

        var relocated = await FileTools.EditAsync(new("sha.txt", [new("a\nb", "c")], stale), _workspace);
        Assert.Equal(("success", "unique_relocation", "line_endings"), (relocated.Outcome, relocated.Strategy, relocated.Match));

        var current = await File.ReadAllBytesAsync(Path("sha.txt"));
        var exact = await FileTools.EditAsync(new("sha.txt", [new("c", "d")], Sha(current), RequireSha256Match: true), _workspace);
        Assert.Equal(("success", "exact_revision"), (exact.Outcome, exact.Strategy));
        Assert.Equal(exact.CurrentSha256, Sha(current));
        Assert.Equal(exact.NewSha256, Sha(await File.ReadAllBytesAsync(Path("sha.txt"))));
    }

    [Fact]
    public async Task EditsThatLeaveTheFileUnchangedAreANoopWithoutRewrite()
    {
        var path = Path("same.txt");
        await File.WriteAllBytesAsync(path, Bytes("keep \u201cq\u201d\n"));
        var modified = File.GetLastWriteTimeUtc(path);

        var identical = await Edit("same.txt", "\"q\"", "\"q\"");
        Assert.Equal(("noop", "already_applied", "typographic"), (identical.Outcome, identical.Code, identical.Match));

        var undone = await FileTools.EditAsync(Parse(new
        {
            path = "same.txt",
            edits = new object[] { new { old_text = "keep", new_text = "drop" }, new { old_text = "drop", new_text = "keep" } }
        }), _workspace);
        Assert.Equal("noop", undone.Outcome);
        Assert.Contains("leave the file unchanged", undone.Error, StringComparison.Ordinal);
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
    }

    [Fact]
    public async Task SuccessfulEditsReturnAUnifiedDiffWithLineNumbersAndStat()
    {
        var lines = Enumerable.Range(1, 20).Select(index => $"line {index}\n");
        await File.WriteAllBytesAsync(Path("d.txt"), Bytes(string.Concat(lines)));

        var result = await Edit("d.txt", "line 10\n", "line ten\nline 10.5\n");

        Assert.Equal((2, 1, false), (result.Diff!.Added, result.Diff.Removed, result.Diff.Truncated));
        Assert.Equal(
            "@@ -7,7 +7,8 @@\n line 7\n line 8\n line 9\n-line 10\n+line ten\n+line 10.5\n line 11\n line 12\n line 13\n",
            result.Diff.Text);
        using var provider = JsonDocument.Parse(FileTools.ProviderContent(result));
        Assert.Equal(result.Diff.Text, provider.RootElement.GetProperty("diff").GetProperty("unified").GetString());
        Assert.Equal("exact", provider.RootElement.GetProperty("match").GetString());
    }

    [Fact]
    public async Task ReplacingCreateReturnsADiffAndNewFilesDoNot()
    {
        var created = await FileTools.CreateAsync(new("n.txt", "a\nb\n"), _workspace);
        Assert.Null(created.Diff);

        var replaced = await FileTools.CreateAsync(new("n.txt", "a\nc\n", created.Sha256), _workspace);
        Assert.Equal("replaced", replaced.Operation);
        Assert.Equal("@@ -1,2 +1,2 @@\n a\n-b\n+c\n", replaced.Diff!.Text);
    }

    [Theory]
    [InlineData("{\"path\":\"x\",\"old_text\":\"a\",\"new_text\":\"b\",\"edits\":[{\"old_text\":\"a\",\"new_text\":\"b\"}]}", "not both")]
    [InlineData("{\"path\":\"x\",\"replace_all\":true,\"edits\":[{\"old_text\":\"a\",\"new_text\":\"b\"}]}", "not both")]
    [InlineData("{\"path\":\"x\"}", "or an edits array")]
    [InlineData("{\"path\":\"x\",\"old_text\":\"a\"}", "'new_text'")]
    [InlineData("{\"path\":\"x\",\"edits\":[]}", "1 to 50")]
    [InlineData("{\"path\":\"x\",\"edits\":{}}", "1 to 50")]
    [InlineData("{\"path\":\"x\",\"edits\":[\"a\"]}", "edits[0] must be an object")]
    [InlineData("{\"path\":\"x\",\"edits\":[{\"old_text\":\"\",\"new_text\":\"b\"}]}", "edits[0].old_text")]
    [InlineData("{\"path\":\"x\",\"edits\":[{\"old_text\":\"a\"}]}", "edits[0].new_text")]
    [InlineData("{\"path\":\"x\",\"edits\":[{\"old_text\":\"a\",\"new_text\":\"b\",\"replace_all\":\"yes\"}]}", "edits[0].replace_all")]
    [InlineData("{\"path\":\"x\",\"edits\":[{\"old_text\":\"a\",\"new_text\":\"b\",\"path\":\"y\"}]}", "Supported properties: old_text, new_text, replace_all")]
    [InlineData("{\"path\":\"x\",\"edits\":[{\"old_text\":\"a\",\"old_text\":\"c\",\"new_text\":\"b\"}]}", "duplicate property")]
    [InlineData("{\"path\":\"x\",\"edits\":[{\"old_text\":\"\\ud800\",\"new_text\":\"b\"}]}", "valid Unicode")]
    public void EditsArgumentsAreStrict(string json, string expected)
    {
        Assert.False(FileTools.TryParseEditArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void EditsAreBoundedInCountAndInTotalUtf8Bytes()
    {
        var fifty = Enumerable.Range(0, FileTools.MaxEdits).Select(index => new { old_text = $"a{index}", new_text = "b" }).ToArray();
        Assert.True(FileTools.TryParseEditArguments(JsonSerializer.Serialize(new { path = "x", edits = fifty }), out var parsed, out var error), error);
        Assert.True(parsed!.EditsArray);
        Assert.Equal(FileTools.MaxEdits, parsed.Edits.Count);
        var tooMany = fifty.Append(new { old_text = "z", new_text = "b" }).ToArray();
        Assert.False(FileTools.TryParseEditArguments(JsonSerializer.Serialize(new { path = "x", edits = tooMany }), out _, out _));

        // 3-byte characters: the cap counts UTF-8 bytes, not characters.
        var half = new string('\u20ac', FileTools.MaxCallTextBytes / 6);
        Assert.True(FileTools.TryParseEditArguments(JsonSerializer.Serialize(new { path = "x", old_text = half, new_text = half }), out _, out error), error);
        Assert.False(FileTools.TryParseEditArguments(JsonSerializer.Serialize(new { path = "x", old_text = half + "\u20ac", new_text = half }), out _, out error));
        Assert.Contains($"{FileTools.MaxCallTextBytes}-byte limit", error, StringComparison.Ordinal);
    }

    [Fact]
    public void CreateContentIsBoundedInUtf8Bytes()
    {
        var atLimit = new string('\u00e9', FileTools.MaxCallTextBytes / 2);
        Assert.True(FileTools.TryParseCreateArguments(JsonSerializer.Serialize(new { path = "x", content = atLimit }), out _, out var error), error);
        Assert.False(FileTools.TryParseCreateArguments(JsonSerializer.Serialize(new { path = "x", content = atLimit + "e" }), out _, out error));
        Assert.Contains($"{FileTools.MaxCallTextBytes + 1} UTF-8 bytes", error, StringComparison.Ordinal);
        Assert.True(FileTools.MaxCallTextBytes + 4_096 == HarnessProviderLimits.MaxToolArgumentsBytes);
    }

    private FileTools.EditFileArguments Parse(object arguments)
    {
        Assert.True(FileTools.TryParseEditArguments(JsonSerializer.Serialize(arguments), out var parsed, out var error), error);
        return parsed!;
    }

    private Task<FileTools.EditFileResult> Edit(string path, string oldText, string newText) =>
        FileTools.EditAsync(Parse(new { path, old_text = oldText, new_text = newText }), _workspace);

    private static byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
    private string Path(string relative) => System.IO.Path.Combine(_workspace, relative);
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
