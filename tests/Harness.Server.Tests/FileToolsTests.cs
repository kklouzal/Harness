using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class FileToolsTests : IDisposable
{
    // Each instance owns its parent, which also holds the root's publication staging sibling.
    private readonly string _root;
    private readonly string _workspace;

    public FileToolsTests()
    {
        _root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "harness-file-tools", Guid.NewGuid().ToString("N"));
        _workspace = System.IO.Path.Combine(_root, "workspace");
        Directory.CreateDirectory(_workspace);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"path\":\"x\",\"start_line\":0}")]
    [InlineData("{\"path\":\"x\",\"start_line\":3,\"end_line\":2}")]
    [InlineData("{\"path\":\"x\",\"start_byte\":-1}")]
    [InlineData("{\"path\":\"x\",\"start_byte\":1,\"start_line\":1}")]
    [InlineData("{\"path\":\"x\",\"start_byte\":1,\"end_line\":2}")]
    [InlineData("{\"path\":\"x\",\"extra\":true}")]
    [InlineData("{\"path\":\"x\",\"path\":\"y\"}")]
    [InlineData("not-json")]
    public void ReadArgumentsAreStrict(string json)
    {
        Assert.False(FileTools.TryParseReadArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("{\"path\":\"x\",\"encoding\":\"binary\"}")]
    [InlineData("{\"path\":\"x\",\"encoding\":null}")]
    [InlineData("{\"path\":\"x\",\"encoding\":\"hex\",\"start_line\":1}")]
    [InlineData("{\"path\":\"x\",\"encoding\":\"base64\",\"end_line\":1}")]
    public void BinaryReadArgumentsRejectInvalidModesAndLineSelectors(string json)
    {
        Assert.False(FileTools.TryParseReadArguments(json, out _, out _));
    }

    [Theory]
    [InlineData("hex")]
    [InlineData("base64")]
    public async Task BinaryReadReturnsExactBytesWithWholeFileHashAndByteContinuation(string encoding)
    {
        var rawLimit = encoding == "hex" ? FileTools.MaxReadContentBytes / 2 : FileTools.MaxReadContentBytes / 4 * 3;
        var bytes = Enumerable.Range(0, rawLimit + 7).Select(index => (byte)index).ToArray();
        await File.WriteAllBytesAsync(Path("binary.bin"), bytes);
        Assert.True(FileTools.TryParseReadArguments(
            JsonSerializer.Serialize(new { path = "binary.bin", encoding }), out var arguments, out var error), error);
        var first = await FileTools.ReadAsync(arguments!, _workspace);
        Assert.Equal("truncated", first.Code);
        Assert.Equal(Sha(bytes), first.Metadata!.Sha256);
        Assert.Equal(encoding, first.Encoding);
        Assert.Equal(FileTools.MaxReadContentBytes, first.Content.Length);
        var second = await FileTools.ReadAsync(arguments! with { StartByte = first.NextByte }, _workspace);
        Assert.Equal("ok", second.Code);
        Assert.Null(second.NextByte);
        byte[] Decode(string value) => encoding == "hex" ? Convert.FromHexString(value) : Convert.FromBase64String(value);
        Assert.Equal(bytes, Decode(first.Content).Concat(Decode(second.Content)).ToArray());
        using var provider = JsonDocument.Parse(FileTools.ProviderContent(first));
        Assert.Equal(first.Content, provider.RootElement.GetProperty("content").GetString());
        Assert.False(provider.RootElement.GetProperty("metadata").TryGetProperty("total_lines", out _));
        Assert.Equal(encoding, provider.RootElement.GetProperty("encoding").GetString());
        Assert.Equal("invalid_utf8", (await Read("binary.bin")).Code);
    }

    [Theory]
    [InlineData("hex")]
    [InlineData("base64")]
    public async Task BinaryReadsPermitArbitraryOffsetsAndEmptyFilesButRejectOffsetsPastEnd(string encoding)
    {
        await File.WriteAllBytesAsync(Path("binary.bin"), [0xff, 0x80, 0]);
        var result = await FileTools.ReadAsync(new("binary.bin", 1, null, 1, encoding), _workspace);
        Assert.Equal(encoding == "hex" ? "8000" : "gAA=", result.Content);
        Assert.Equal("invalid_byte_offset", (await FileTools.ReadAsync(new("binary.bin", 1, null, 4, encoding), _workspace)).Code);
        Assert.Equal("", (await FileTools.ReadAsync(new("binary.bin", 1, null, 3, encoding), _workspace)).Content);
        await File.WriteAllBytesAsync(Path("empty.bin"), []);
        result = await FileTools.ReadAsync(new("empty.bin", 1, null, Encoding: encoding), _workspace);
        Assert.Equal(("ok", "", false), (result.Code, result.Content, result.HasMore));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"path\":\"x\",\"old_text\":\"\",\"new_text\":\"y\",\"expected_sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}")]
    [InlineData("{\"path\":\"x\",\"old_text\":\"x\",\"new_text\":\"y\",\"expected_sha256\":\"ABCDEF\"}")]
    [InlineData("{\"path\":\"x\",\"old_text\":\"x\",\"new_text\":\"y\",\"expected_sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"extra\":1}")]
    [InlineData("{\"path\":\"x\",\"old_text\":\"x\",\"new_text\":\"y\",\"expected_sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"require_sha256_match\":1}")]
    public void EditArgumentsAreStrict(string json)
    {
        Assert.False(FileTools.TryParseEditArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"path\":\"x\"}")]
    [InlineData("{\"path\":\"x\",\"content\":1}")]
    [InlineData("{\"path\":\"x\",\"content\":\"y\",\"expected_sha256\":\"ABCDEF\"}")]
    [InlineData("{\"path\":\"x\",\"content\":\"y\",\"extra\":1}")]
    public void CreateArgumentsAreStrict(string json)
    {
        Assert.False(FileTools.TryParseCreateArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void CreateArgumentsAllowEmptyContentAndOptionalExpectedHash()
    {
        var hash = new string('a', 64);
        Assert.True(FileTools.TryParseCreateArguments(
            $"{{\"path\":\"empty.txt\",\"content\":\"\",\"expected_sha256\":\"{hash}\"}}",
            out var arguments, out var error));
        Assert.Null(error);
        Assert.Equal(new FileTools.CreateFileArguments("empty.txt", "", hash), arguments);
    }

    [Fact]
    public void EditArgumentsSupportOptionalStrictRevisionMatching()
    {
        var hash = new string('a', 64);
        Assert.True(FileTools.TryParseEditArguments(
            $"{{\"path\":\"x\",\"old_text\":\"a\",\"new_text\":\"b\",\"expected_sha256\":\"{hash}\",\"require_sha256_match\":true}}",
            out var arguments, out var error), error);
        Assert.True(arguments!.RequireSha256Match);

        Assert.True(FileTools.TryParseEditArguments(
            $"{{\"path\":\"x\",\"old_text\":\"a\",\"new_text\":\"b\",\"expected_sha256\":\"{hash}\"}}",
            out arguments, out error), error);
        Assert.False(arguments!.RequireSha256Match);
    }

    [Fact]
    public void DiscoveryArgumentsApplySmallDefaultsAndRejectMalformedInput()
    {
        Assert.True(FileTools.TryParseListArguments("{}", out var list, out var listError));
        Assert.Null(listError);
        Assert.Equal(
            new FileTools.ListFileArguments(
                ".", null, false, false, FileTools.DefaultListLimit),
            list);

        Assert.True(FileTools.TryParseSearchArguments(
            """{"query":"needle"}""", out var search, out var searchError));
        Assert.Null(searchError);
        Assert.Equal(
            new FileTools.SearchFileArguments(
                "needle", ".", null, false, true, false, FileTools.DefaultSearchLimit),
            search);

        foreach (var json in new[]
                 {
                     "{\"path\":\"\"}",
                     "{\"recursive\":1}",
                     "{\"limit\":0}",
                     $"{{\"limit\":{FileTools.MaxListLimit + 1}}}",
                     "{\"extra\":true}",
                     "{\"path\":\".\",\"path\":\"src\"}"
                 })
        {
            Assert.False(FileTools.TryParseListArguments(json, out _, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }

        foreach (var json in new[]
                 {
                     "{}",
                     "{\"query\":\"\"}",
                     "{\"query\":\"two\\nlines\"}",
                     "{\"query\":\"x\",\"regex\":1}",
                     "{\"query\":\"x\",\"limit\":0}",
                     $"{{\"query\":\"x\",\"limit\":{FileTools.MaxSearchLimit + 1}}}",
                     "{\"query\":\"x\",\"extra\":true}",
                     "{\"query\":\"x\",\"query\":\"y\"}"
                 })
        {
            Assert.False(FileTools.TryParseSearchArguments(json, out _, out var error));
            Assert.False(string.IsNullOrWhiteSpace(error));
        }
    }

    [Fact]
    public async Task ListIsSortedBoundedAndNeverFollowsSymbolicLinks()
    {
        Directory.CreateDirectory(Path("src/nested"));
        Directory.CreateDirectory(Path(".private"));
        await File.WriteAllTextAsync(Path("alpha.txt"), "alpha");
        await File.WriteAllTextAsync(Path("src/zeta.cs"), "zeta");
        await File.WriteAllTextAsync(Path("src/nested/beta.cs"), "beta");
        await File.WriteAllTextAsync(Path(".private/hidden.txt"), "hidden");
        Directory.CreateSymbolicLink(Path("src-link"), Path("src"));

        var immediate = FileTools.List(
            new FileTools.ListFileArguments(".", null, false, false, 100), _workspace);
        Assert.Equal("success", immediate.Outcome);
        Assert.Equal(
            [
                new FileTools.ListFileEntry("alpha.txt", "file", 5),
                new FileTools.ListFileEntry("src", "directory"),
                new FileTools.ListFileEntry("src-link", "symlink")
            ],
            immediate.Entries);

        var recursive = FileTools.List(
            new FileTools.ListFileArguments(".", "*.cs", true, false, 100), _workspace);
        Assert.Equal(
            [
                new FileTools.ListFileEntry("src/nested/beta.cs", "file", 4),
                new FileTools.ListFileEntry("src/zeta.cs", "file", 4)
            ],
            recursive.Entries);
        Assert.DoesNotContain(recursive.Entries, entry => entry.Path.StartsWith("src-link/"));

        var bounded = FileTools.List(
            new FileTools.ListFileArguments(".", null, true, true, 2), _workspace);
        Assert.Equal(("success", "truncated", true, 2),
            (bounded.Outcome, bounded.Code, bounded.Truncated, bounded.Entries.Count));

        var outside = FileTools.List(
            new FileTools.ListFileArguments("../", null, false, false, 100), _workspace);
        var file = FileTools.List(
            new FileTools.ListFileArguments("alpha.txt", null, false, false, 100), _workspace);
        Assert.Equal(("error", "path_outside_workspace"), (outside.Outcome, outside.Code));
        Assert.Equal(("error", "not_directory"), (file.Outcome, file.Code));
    }

    [Fact]
    public async Task SearchSupportsLiteralRegexGlobAndTextSafetyBounds()
    {
        Directory.CreateDirectory(Path("src/nested"));
        Directory.CreateDirectory(Path(".private"));
        await File.WriteAllTextAsync(
            Path("src/alpha.cs"), "Needle one\nnone\nneedle two\n", new UTF8Encoding(false));
        await File.WriteAllBytesAsync(
            Path("src/nested/bom.cs"),
            [0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes("Needle three\n")]);
        await File.WriteAllTextAsync(Path("src/ignored.txt"), "Needle ignored");
        await File.WriteAllTextAsync(
            Path("src/long.cs"), new string('x', 2_000) + "Needle tail");
        await File.WriteAllTextAsync(Path(".private/hidden.cs"), "Needle hidden");
        await File.WriteAllBytesAsync(Path("src/invalid.cs"), [0xff, 0xfe]);
        await using (var oversized = new FileStream(Path("src/oversized.cs"), FileMode.CreateNew))
            oversized.SetLength(FileTools.MaxSearchFileBytes + 1L);

        var literal = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(
                "needle", ".", "*.cs", false, false, false, 100),
            _workspace);
        Assert.Equal(("success", "ok", false),
            (literal.Outcome, literal.Code, literal.Truncated));
        Assert.Equal(
            [
                ("src/alpha.cs", 1),
                ("src/alpha.cs", 3),
                ("src/long.cs", 1),
                ("src/nested/bom.cs", 1)
            ],
            literal.Matches.Select(match => (match.Path, match.Line)));
        Assert.Equal("Needle one", literal.Matches[0].Text);
        Assert.Equal("needle two", literal.Matches[1].Text);
        Assert.Equal("Needle three", literal.Matches[3].Text);
        var longMatch = literal.Matches.Single(match => match.Path == "src/long.cs");
        Assert.Contains("Needle tail", longMatch.Text, StringComparison.Ordinal);
        Assert.StartsWith("…", longMatch.Text, StringComparison.Ordinal);
        Assert.InRange(longMatch.Text.EnumerateRunes().Count(), 1, FileTools.MaxSearchLineCharacters);
        Assert.Equal(2, literal.SkippedFiles);

        var regex = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(
                "^Needle (one|three)$", "src", "*.cs", true, true, false, 100),
            _workspace);
        Assert.Equal(2, regex.Matches.Count);

        await File.WriteAllTextAsync(Path("src/regex.cs"), "R4G-D ground truth\n");
        var wordClasses = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(
                @"R4G-\w+ \w+", "src/regex.cs", null, true, true, false, 10),
            _workspace);
        var extraHyphen = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(
                @"R4G-\w+- \w+", "src/regex.cs", null, true, true, false, 10),
            _workspace);
        Assert.Single(wordClasses.Matches);
        Assert.Empty(extraHyphen.Matches);
        Assert.Contains(".NET nonbacktracking regex", FileTools.SearchToolDefinition.Description,
            StringComparison.Ordinal);
        Assert.Contains("not rg", FileTools.SearchToolDefinition.Description,
            StringComparison.Ordinal);

        var bounded = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(
                "needle", ".", "*.cs", false, false, false, 1),
            _workspace);
        Assert.Equal(("success", "truncated", true, 1),
            (bounded.Outcome, bounded.Code, bounded.Truncated, bounded.Matches.Count));

        var invalidRegex = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(
                "(?=unsupported)", ".", null, true, true, false, 10),
            _workspace);
        Assert.Equal(("error", "invalid_regex"),
            (invalidRegex.Outcome, invalidRegex.Code));

        using var provider = JsonDocument.Parse(FileTools.ProviderContent(literal));
        Assert.Equal(4, provider.RootElement.GetProperty("matches").GetArrayLength());
        Assert.Equal(2, provider.RootElement.GetProperty("skipped_files").GetInt32());
    }

    // A progress bar redraws its line with a CR alone; a line number must name the same line in file_read.
    [Theory]
    [InlineData(false, "needle")]
    [InlineData(true, "^needle$")]
    public async Task SearchNumbersLinesAsFileReadDoes(bool regex, string query)
    {
        await File.WriteAllTextAsync(Path("build.log"), "10%\r50%\r100%\r\nplain\r\n\nneedle\r\nlast");

        var found = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(query, "build.log", null, regex, true, false, 10), _workspace);

        var match = Assert.Single(found.Matches);
        Assert.Equal((4, "needle"), (match.Line, match.Text));
        var read = await FileTools.ReadAsync(new FileTools.ReadFileArguments("build.log", match.Line, match.Line), _workspace);
        Assert.Equal("needle\r\n", read.Content);
    }

    [Fact]
    public async Task SearchHiddenPathsAreExplicitAndBroadTraversalDoesNotStarveShallowSiblings()
    {
        Directory.CreateDirectory(Path(".harness/logs"));
        Directory.CreateDirectory(Path(".tmp"));
        await File.WriteAllTextAsync(
            Path(".harness/logs/earlier.txt"), "hidden needle", new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            Path(".tmp/a13-smoke.txt"), "hidden needle", new UTF8Encoding(false));

        var ordinary = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(
                "hidden needle", ".", null, false, true, false, 10),
            _workspace);
        var explicitHiddenRoot = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(
                "hidden needle", ".tmp", null, false, true, false, 10),
            _workspace);
        var broadHidden = await FileTools.SearchAsync(
            new FileTools.SearchFileArguments(
                "hidden needle", ".", "**", false, true, true, 1),
            _workspace);

        Assert.Empty(ordinary.Matches);
        Assert.False(ordinary.IncludeHidden);
        Assert.Equal(".tmp/a13-smoke.txt", Assert.Single(explicitHiddenRoot.Matches).Path);
        Assert.Equal(".tmp/a13-smoke.txt", Assert.Single(broadHidden.Matches).Path);
        Assert.True(broadHidden.IncludeHidden);
        Assert.True(broadHidden.Truncated);
        Assert.Contains("Search stopped at its limit of 1 matching lines", broadHidden.Warning,
            StringComparison.Ordinal);

        using var provider = JsonDocument.Parse(FileTools.ProviderContent(broadHidden));
        Assert.True(provider.RootElement.GetProperty("include_hidden").GetBoolean());
        Assert.Contains("Narrow path", provider.RootElement.GetProperty("warning").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task SearchRejectsEscapesAndDoesNotFollowOutsideSymbolicLinks()
    {
        var privateDirectory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "harness-search-private", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(privateDirectory);
        await File.WriteAllTextAsync(
            System.IO.Path.Combine(privateDirectory, "secret.txt"), "private needle");
        Directory.CreateSymbolicLink(Path("outside"), privateDirectory);
        try
        {
            var search = await FileTools.SearchAsync(
                new FileTools.SearchFileArguments(
                    "needle", ".", null, false, true, true, 100),
                _workspace);
            var escaped = await FileTools.SearchAsync(
                new FileTools.SearchFileArguments(
                    "needle", "../", null, false, true, false, 100),
                _workspace);

            Assert.Empty(search.Matches);
            Assert.Equal(("error", "path_outside_workspace"),
                (escaped.Outcome, escaped.Code));
        }
        finally
        {
            Directory.Delete(privateDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task ReadDefaultsRangesAndReportsWholeFileMetadataExactly()
    {
        var bytes = Encoding.UTF8.GetBytes("alpha\r\nbéta\r\nlast");
        await File.WriteAllBytesAsync(Path("sample.txt"), bytes);
        var before = DateTime.UtcNow.AddSeconds(-2);

        var all = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("sample.txt", 1, null), _workspace);
        var range = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("sample.txt", 2, 2), _workspace);

        Assert.Equal("success", all.Outcome);
        Assert.Equal("alpha\r\nbéta\r\nlast", all.Content);
        Assert.Equal((1, (int?)3), (all.ReturnedStartLine, all.ReturnedEndLine));
        Assert.False(all.HasMore);
        Assert.NotNull(all.Metadata);
        Assert.Equal(bytes.Length, all.Metadata.SizeBytes);
        Assert.Equal(Sha(bytes), all.Metadata.Sha256);
        Assert.Equal(3, all.Metadata.TotalLines);
        Assert.False(all.Metadata.FinalNewline);
        Assert.False(all.Metadata.Bom);
        Assert.True(all.Metadata.ModifiedUtc.UtcDateTime >= before);

        Assert.Equal("béta\r\n", range.Content);
        Assert.Equal((2, (int?)2, true, (int?)3),
            (range.ReturnedStartLine, range.ReturnedEndLine, range.HasMore, range.NextLine));
        Assert.Equal(all.Metadata, range.Metadata);
    }

    [Theory]
    [InlineData("replace", false)]
    [InlineData("unlink", false)]
    [InlineData("outside_symlink", false)]
    [InlineData("replace", true)]
    public async Task ReadMetadataStaysWithPinnedBytesWhenItsPathChanges(string change, bool absolutePath)
    {
        const string original = "original one\r\noriginal two界\noriginal last";
        var bytes = Encoding.UTF8.GetBytes(original);
        var path = Path("snapshot.txt");
        await File.WriteAllBytesAsync(path, bytes);
        File.SetLastWriteTimeUtc(path, new DateTime(2005, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        var pinnedModified = File.GetLastWriteTimeUtc(path);
        var replacementModified = new DateTime(2022, 3, 4, 5, 6, 7, DateTimeKind.Utc);
        Assert.NotEqual(pinnedModified, replacementModified);
        var outside = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "harness-snapshot-private", Guid.NewGuid().ToString("N"));
        var barriers = 0;
        try
        {
            var result = await FileTools.ReadAsync(
                new FileTools.ReadFileArguments(absolutePath ? path : "snapshot.txt", 1, null),
                _workspace,
                beforeMetadata: async () =>
                {
                    barriers++;
                    if (change == "unlink")
                    {
                        File.Delete(path);
                        return;
                    }
                    File.Move(path, Path("pinned-original.txt"));
                    if (change == "outside_symlink")
                    {
                        Directory.CreateDirectory(outside);
                        var target = System.IO.Path.Combine(outside, "replacement.txt");
                        await File.WriteAllTextAsync(target, "outside replacement fixture");
                        File.SetLastWriteTimeUtc(target, replacementModified);
                        File.CreateSymbolicLink(path, target);
                    }
                    else
                    {
                        await File.WriteAllTextAsync(path, "replacement fixture");
                        File.SetLastWriteTimeUtc(path, replacementModified);
                    }
                });

            Assert.Equal(1, barriers);
            Assert.Equal(("success", "ok", original), (result.Outcome, result.Code, result.Content));
            Assert.Equal("snapshot.txt", result.Path);
            Assert.Equal(bytes.Length, result.Metadata!.SizeBytes);
            Assert.Equal(Sha(bytes), result.Metadata.Sha256);
            Assert.Equal(pinnedModified, result.Metadata.ModifiedUtc.UtcDateTime);
            Assert.Equal(3, result.Metadata.TotalLines);
            Assert.False(result.Metadata.FinalNewline);
            Assert.Equal(absolutePath, result.Note is not null);
            if (change == "unlink") Assert.False(File.Exists(path));
            else
            {
                Assert.NotEqual(pinnedModified, File.GetLastWriteTimeUtc(path));
                if (change == "outside_symlink")
                    Assert.Equal("invalid_path", (await Read("snapshot.txt")).Code);
                else
                {
                    Assert.Equal(replacementModified, File.GetLastWriteTimeUtc(path));
                    Assert.Equal("replacement fixture", await File.ReadAllTextAsync(path));
                }
            }
        }
        finally
        {
            if (Directory.Exists(outside)) Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task ReadPreservesLfCrLfBomAndMissingFinalNewline()
    {
        var bom = new byte[] { 0xef, 0xbb, 0xbf };
        var bytes = bom.Concat(Encoding.UTF8.GetBytes("one\ntwo\r\nthree")).ToArray();
        await File.WriteAllBytesAsync(Path("mixed.txt"), bytes);

        var result = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("mixed.txt", 1, null), _workspace);

        Assert.True(result.Outcome == "success", result.Error);
        Assert.Equal("\ufeffone\ntwo\r\nthree", result.Content);
        Assert.True(result.Metadata!.Bom);
        Assert.False(result.Metadata.FinalNewline);
        Assert.Equal(3, result.Metadata.TotalLines);
    }

    [Fact]
    public async Task ReadReportsClampedAndOutOfBoundsLineRangesWithoutWarningForEmptyDefault()
    {
        await File.WriteAllTextAsync(Path("short.txt"), "one\ntwo\n", new UTF8Encoding(false));
        await File.WriteAllTextAsync(Path("empty.txt"), "", new UTF8Encoding(false));

        var clamped = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("short.txt", 2, 20), _workspace);
        var beyond = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("short.txt", 20, null), _workspace);
        var empty = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("empty.txt", 1, null), _workspace);

        Assert.Equal(("success", "range_clamped", "two\n", (int?)2),
            (clamped.Outcome, clamped.Code, clamped.Content, clamped.ReturnedEndLine));
        Assert.Contains("exceeds", clamped.Warning, StringComparison.Ordinal);
        Assert.Equal(("success", "range_out_of_bounds", ""),
            (beyond.Outcome, beyond.Code, beyond.Content));
        Assert.Contains("exceeds", beyond.Warning, StringComparison.Ordinal);
        Assert.Equal(("success", "ok", "", (string?)null),
            (empty.Outcome, empty.Code, empty.Content, empty.Warning));
    }

    [Fact]
    public async Task ReadBoundsAtCompleteLinesAndReturnsMaximumUtf8PrefixForOversizedLine()
    {
        var line = new string('é', 30_000) + "\n";
        await File.WriteAllTextAsync(Path("bounded.txt"), line + line + line, new UTF8Encoding(false));

        var bounded = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("bounded.txt", 1, null), _workspace);
        Assert.Equal(line + line, bounded.Content);
        Assert.Equal(Encoding.UTF8.GetByteCount(line + line), Encoding.UTF8.GetByteCount(bounded.Content));
        Assert.Equal((true, (int?)3), (bounded.HasMore, bounded.NextLine));
        Assert.Equal(("success", "truncated", true),
            (bounded.Outcome, bounded.Code, bounded.ContentTruncated));
        Assert.Contains(FileTools.MaxReadContentBytes.ToString(), bounded.Warning, StringComparison.Ordinal);

        await File.WriteAllTextAsync(
            Path("huge.txt"), new string('界', FileTools.MaxReadContentBytes), new UTF8Encoding(false));
        var huge = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("huge.txt", 1, null), _workspace);
        Assert.Equal(("success", "truncated", true, (int?)null, true),
            (huge.Outcome, huge.Code, huge.HasMore, huge.NextLine, huge.ContentTruncated));
        Assert.Equal(FileTools.MaxReadContentBytes - 2, Encoding.UTF8.GetByteCount(huge.Content));
        Assert.Equal(new string('界', (FileTools.MaxReadContentBytes - 2) / 3), huge.Content);
        Assert.DoesNotContain('\uFFFD', huge.Content);
        Assert.Equal(FileTools.MaxReadContentBytes - 2, huge.NextByte);
        Assert.Contains($"continue at byte {huge.NextByte}", huge.Warning,
            StringComparison.Ordinal);

        using var provider = JsonDocument.Parse(FileTools.ProviderContent(huge));
        Assert.Equal(FileTools.MaxReadContentBytes - 2,
            provider.RootElement.GetProperty("content_bytes").GetInt32());
        Assert.Equal(FileTools.MaxReadContentBytes,
            provider.RootElement.GetProperty("max_content_bytes").GetInt32());
        Assert.True(provider.RootElement.GetProperty("content_truncated").GetBoolean());
        var providerContent = provider.RootElement.GetProperty("content").GetString()!;
        Assert.EndsWith(
            $"[HARNESS_TRUNCATED sha256={huge.Metadata!.Sha256} " +
            $"next_start_byte={huge.NextByte} total_bytes={huge.Metadata.SizeBytes}]",
            providerContent, StringComparison.Ordinal);
        Assert.True(provider.RootElement.GetProperty("provider_content_bytes").GetInt32()
            > provider.RootElement.GetProperty("content_bytes").GetInt32());
        Assert.Contains("without splitting UTF-8",
            provider.RootElement.GetProperty("warning").GetString(), StringComparison.Ordinal);
        Assert.Equal(huge.NextByte, provider.RootElement.GetProperty("next_byte").GetInt32());
    }

    [Fact]
    public async Task LargeFilesAreStreamedForReadsAndRejectedBeforeMutationBuffering()
    {
        var path = Path("large-sparse.txt");
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            stream.SetLength(FileTools.MaxMutationFileBytes + 1L);

        var read = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("large-sparse.txt", 1, null), _workspace);
        var edit = await Edit(
            "large-sparse.txt", "target", "replacement", new string('0', 64));
        var replace = await Create(
            "large-sparse.txt", "replacement", new string('0', 64));

        Assert.Equal(("success", "truncated", FileTools.MaxReadContentBytes),
            (read.Outcome, read.Code, Encoding.UTF8.GetByteCount(read.Content)));
        Assert.Equal(FileTools.MaxMutationFileBytes + 1L, read.Metadata!.SizeBytes);
        Assert.Equal(("error", "file_too_large"), (edit.Outcome, edit.Code));
        Assert.Equal(("error", "file_too_large"), (replace.Outcome, replace.Code));
    }

    [Fact]
    public async Task ReadNeverReturnsMoreThanTheDocumentedByteLimit()
    {
        await File.WriteAllBytesAsync(
            Path("one-byte-over-limit.txt"),
            new byte[FileTools.MaxReadContentBytes + 1]);

        var result = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("one-byte-over-limit.txt", 1, null), _workspace);

        Assert.Equal(("success", "truncated"), (result.Outcome, result.Code));
        Assert.Equal(FileTools.MaxReadContentBytes, Encoding.UTF8.GetByteCount(result.Content));
        Assert.Equal(FileTools.MaxReadContentBytes, result.NextByte);
    }

    [Fact]
    public async Task ReadByteContinuationExactlyReconstructsOversizedAsciiLine()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('x', FileTools.MaxReadContentBytes * 2 + 17));
        await File.WriteAllBytesAsync(Path("ascii-huge.txt"), bytes);

        var reconstructed = new List<byte>();
        int? offset = null;
        do
        {
            var result = await FileTools.ReadAsync(
                new FileTools.ReadFileArguments("ascii-huge.txt", 1, null, offset), _workspace);
            Assert.Equal(offset, result.RequestedStartByte);
            Assert.Equal(offset ?? 0, result.ReturnedStartByte);
            Assert.InRange(Encoding.UTF8.GetByteCount(result.Content), 0, FileTools.MaxReadContentBytes);
            reconstructed.AddRange(Encoding.UTF8.GetBytes(result.Content));
            offset = result.NextByte;
        } while (offset is not null);

        Assert.Equal(bytes, reconstructed);
    }

    [Fact]
    public async Task ReadByteContinuationExactlyReconstructsOversizedMultibyteLine()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('界', FileTools.MaxReadContentBytes));
        await File.WriteAllBytesAsync(Path("multibyte-huge.txt"), bytes);

        var reconstructed = new List<byte>();
        int? offset = null;
        do
        {
            var result = await FileTools.ReadAsync(
                new FileTools.ReadFileArguments("multibyte-huge.txt", 1, null, offset), _workspace);
            Assert.DoesNotContain('\uFFFD', result.Content);
            Assert.InRange(Encoding.UTF8.GetByteCount(result.Content), 0, FileTools.MaxReadContentBytes);
            reconstructed.AddRange(Encoding.UTF8.GetBytes(result.Content));
            offset = result.NextByte;
        } while (offset is not null);

        Assert.Equal(bytes, reconstructed);
    }

    [Fact]
    public async Task ReadByteContinuationRejectsOutOfRangeAndMidCodePointOffsets()
    {
        var bytes = Encoding.UTF8.GetBytes("a界z");
        await File.WriteAllBytesAsync(Path("offsets.txt"), bytes);

        var midCodePoint = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("offsets.txt", 1, null, 2), _workspace);
        var outOfRange = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("offsets.txt", 1, null, bytes.Length + 1), _workspace);
        var atEnd = await FileTools.ReadAsync(
            new FileTools.ReadFileArguments("offsets.txt", 1, null, bytes.Length), _workspace);

        Assert.Equal(("error", "invalid_byte_offset"), (midCodePoint.Outcome, midCodePoint.Code));
        Assert.Equal(("error", "invalid_byte_offset"), (outOfRange.Outcome, outOfRange.Code));
        Assert.All(new[] { midCodePoint, outOfRange }, result =>
        {
            Assert.Equal(Sha(bytes), result.Metadata!.Sha256);
            Assert.Equal(bytes.Length, result.Metadata.SizeBytes);
        });
        Assert.Equal(("success", "", false, (int?)bytes.Length, (int?)bytes.Length),
            (atEnd.Outcome, atEnd.Content, atEnd.HasMore,
                atEnd.ReturnedStartByte, atEnd.ReturnedEndByte));
    }

    [Fact]
    public async Task ReadRejectsInvalidUtf8AndInvalidPaths()
    {
        await File.WriteAllBytesAsync(Path("binary.bin"), new byte[] { 0xff, 0xfe, 0x00 });
        Directory.CreateDirectory(Path("dir"));

        Assert.Equal("invalid_utf8", (await Read("binary.bin")).Code);
        // An absolute path inside this workspace names the same confined file; others stay invalid.
        var absolute = await Read(Path("binary.bin"));
        Assert.Equal(("invalid_utf8", "binary.bin"), (absolute.Code, absolute.Path));
        Assert.NotNull(absolute.Note);
        Assert.Equal("invalid_path", (await Read("/etc/hostname")).Code);
        Assert.Equal("path_outside_workspace", (await Read("../outside")).Code);
        Assert.Equal("not_file", (await Read("dir")).Code);
        Assert.Equal("not_found", (await Read("missing")).Code);
    }

    [Fact]
    public async Task ReadRejectsWorkspaceSymbolicLinksWithoutOpeningTheirTargets()
    {
        var privateDirectory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "harness-file-private", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(privateDirectory);
        var privateFile = System.IO.Path.Combine(privateDirectory, "secret.txt");
        const string secret = "must-not-cross-file-boundary";
        await File.WriteAllTextAsync(privateFile, secret, new UTF8Encoding(false));
        Directory.CreateSymbolicLink(Path("escaped-directory"), privateDirectory);
        File.CreateSymbolicLink(Path("escaped-file"), privateFile);
        try
        {
            var directLink = await Read("escaped-file");
            var directoryLink = await Read("escaped-directory/secret.txt");

            Assert.Equal(("error", "invalid_path"), (directLink.Outcome, directLink.Code));
            Assert.Equal(("error", "invalid_path"), (directoryLink.Outcome, directoryLink.Code));
            Assert.DoesNotContain(secret, directLink.Content, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, directoryLink.Content, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(privateDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task EditWithExpectedHashReplacesOneExactOrdinalOccurrenceAndPreservesBytesAndMode()
    {
        var original = new byte[] { 0xef, 0xbb, 0xbf }
            .Concat(Encoding.UTF8.GetBytes("Alpha\r\nbeta\r\nlast"))
            .ToArray();
        var path = Path("edit.txt");
        await File.WriteAllBytesAsync(path, original);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var result = await FileTools.EditAsync(
            new FileTools.EditFileArguments("edit.txt", [new("beta", "BÉTA")], Sha(original)), _workspace);

        var actual = await File.ReadAllBytesAsync(path);
        Assert.Equal(("success", "edited", "exact_revision", true),
            (result.Outcome, result.Code, result.Strategy, result.Changed));
        Assert.Equal(Sha(original), result.CurrentSha256);
        Assert.Equal(result.NewSha256, Sha(actual));
        using (var provider = JsonDocument.Parse(FileTools.ProviderContent(result)))
        {
            Assert.Equal(Sha(original),
                provider.RootElement.GetProperty("before_sha256").GetString());
            Assert.Equal(Sha(actual),
                provider.RootElement.GetProperty("after_sha256").GetString());
            Assert.False(provider.RootElement.TryGetProperty("current_sha256", out _));
            Assert.False(provider.RootElement.TryGetProperty("new_sha256", out _));
        }
        Assert.Equal("\ufeffAlpha\r\nBÉTA\r\nlast", Encoding.UTF8.GetString(actual));
        Assert.False(actual[^1] == (byte)'\n');
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        Assert.Empty(Directory.EnumerateFiles(_workspace, ".*.tmp"));
        AssertNoStagedFiles();
    }

    [Fact]
    public async Task EditRelocatesOneExactOrdinalMatchWhenExpectedRevisionIsStale()
    {
        var expected = Encoding.UTF8.GetBytes("target here\n");
        await File.WriteAllBytesAsync(Path("stale.txt"), Encoding.UTF8.GetBytes("unrelated\ntarget here\n"));
        var currentBefore = await File.ReadAllBytesAsync(Path("stale.txt"));

        var result = await Edit("stale.txt", "target", "changed", Sha(expected));

        var actual = await File.ReadAllBytesAsync(Path("stale.txt"));
        Assert.Equal(("success", "edited", "unique_relocation", true),
            (result.Outcome, result.Code, result.Strategy, result.Changed));
        Assert.Equal(Sha(currentBefore), result.CurrentSha256);
        Assert.Equal(Sha(actual), result.NewSha256);
        Assert.Equal("unrelated\nchanged here\n", Encoding.UTF8.GetString(actual));
    }

    [Fact]
    public async Task EditCanRequireTheExactExpectedRevision()
    {
        await File.WriteAllTextAsync(Path("strict.txt"), "unique target", new UTF8Encoding(false));
        var before = await File.ReadAllBytesAsync(Path("strict.txt"));
        var result = await FileTools.EditAsync(
            new FileTools.EditFileArguments(
                "strict.txt", [new("target", "changed")],
                Sha(Encoding.UTF8.GetBytes("stale")), RequireSha256Match: true),
            _workspace);

        Assert.Equal(("conflict", "stale_sha", "strict_revision", false, Sha(before)),
            (result.Outcome, result.Code, result.Strategy, result.Changed, result.CurrentSha256));
        Assert.Equal(before, await File.ReadAllBytesAsync(Path("strict.txt")));
    }

    [Fact]
    public async Task EditStaleMissingAndDuplicateTargetsConflictWithoutWriting()
    {
        var staleExpectedHash = Sha(Encoding.UTF8.GetBytes("target here\n"));

        await File.WriteAllTextAsync(Path("missing.txt"), "TARGET", new UTF8Encoding(false));
        var missingBefore = await File.ReadAllBytesAsync(Path("missing.txt"));
        var missing = await Edit("missing.txt", "target", "changed", staleExpectedHash);
        Assert.Equal(("conflict", "missing_match", "unique_relocation", false, Sha(missingBefore)),
            (missing.Outcome, missing.Code, missing.Strategy, missing.Changed, missing.CurrentSha256));
        Assert.Contains("file has changed since expected_sha256 was read", missing.Error, StringComparison.Ordinal);
        Assert.Equal(missingBefore, await File.ReadAllBytesAsync(Path("missing.txt")));

        await File.WriteAllTextAsync(Path("duplicate.txt"), "target target", new UTF8Encoding(false));
        var duplicateBefore = await File.ReadAllBytesAsync(Path("duplicate.txt"));
        var duplicate = await Edit("duplicate.txt", "target", "changed", staleExpectedHash);
        Assert.Equal(("conflict", "duplicate_match", "unique_relocation", false, Sha(duplicateBefore)),
            (duplicate.Outcome, duplicate.Code, duplicate.Strategy, duplicate.Changed, duplicate.CurrentSha256));
        Assert.Contains("matches exactly once", duplicate.Error, StringComparison.Ordinal);
        Assert.Contains("file has changed since expected_sha256 was read", duplicate.Error, StringComparison.Ordinal);
        Assert.Equal(duplicateBefore, await File.ReadAllBytesAsync(Path("duplicate.txt")));
    }

    [Fact]
    public async Task EditRequiresOneExactOrdinalMatchAtTheExactRevision()
    {
        await File.WriteAllTextAsync(Path("missing.txt"), "TARGET", new UTF8Encoding(false));
        var missingBefore = await File.ReadAllBytesAsync(Path("missing.txt"));
        var missing = await Edit("missing.txt", "target", "changed", Sha(missingBefore));
        Assert.Equal(("conflict", "missing_match", "exact_revision", false),
            (missing.Outcome, missing.Code, missing.Strategy, missing.Changed));
        Assert.Equal(missingBefore, await File.ReadAllBytesAsync(Path("missing.txt")));

        await File.WriteAllTextAsync(Path("duplicate.txt"), "target target", new UTF8Encoding(false));
        var duplicateBefore = await File.ReadAllBytesAsync(Path("duplicate.txt"));
        var duplicate = await Edit("duplicate.txt", "target", "changed", Sha(duplicateBefore));
        Assert.Equal(("conflict", "duplicate_match", "exact_revision", false),
            (duplicate.Outcome, duplicate.Code, duplicate.Strategy, duplicate.Changed));
        Assert.Equal(duplicateBefore, await File.ReadAllBytesAsync(Path("duplicate.txt")));

        await File.WriteAllTextAsync(Path("overlap.txt"), "aaa", new UTF8Encoding(false));
        var overlapBefore = await File.ReadAllBytesAsync(Path("overlap.txt"));
        var overlap = await Edit("overlap.txt", "aa", "changed", Sha(overlapBefore));
        Assert.Equal("duplicate_match", overlap.Code);
        Assert.Equal(overlapBefore, await File.ReadAllBytesAsync(Path("overlap.txt")));
    }

    [Fact]
    public async Task EditDoesNotFuzzyMatchAndIdenticalReplacementIsNoopWithoutRewrite()
    {
        var path = Path("exact.txt");
        await File.WriteAllTextAsync(path, "one  two\n", new UTF8Encoding(false));
        var bytes = await File.ReadAllBytesAsync(path);
        var fuzzy = await Edit("exact.txt", "one two", "changed", Sha(bytes));
        Assert.Equal(("conflict", "missing_match", "exact_revision", false),
            (fuzzy.Outcome, fuzzy.Code, fuzzy.Strategy, fuzzy.Changed));

        var modified = File.GetLastWriteTimeUtc(path);
        var noop = await Edit("exact.txt", "one  two", "one  two", Sha(bytes));
        Assert.Equal(("noop", "already_applied", "exact_revision", false),
            (noop.Outcome, noop.Code, noop.Strategy, noop.Changed));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));

        var staleNoop = await Edit(
            "exact.txt", "one  two", "one  two", Sha(Encoding.UTF8.GetBytes("stale")));
        Assert.Equal(("noop", "already_applied", "unique_relocation", false),
            (staleNoop.Outcome, staleNoop.Code, staleNoop.Strategy, staleNoop.Changed));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task EditRejectsInvalidUtf8AndPathsWithoutWriting()
    {
        await File.WriteAllBytesAsync(Path("bad.bin"), new byte[] { 0xff, 0x00 });
        var invalid = await Edit("bad.bin", "x", "y", new string('a', 64));
        Assert.Equal(("error", "invalid_utf8", false), (invalid.Outcome, invalid.Code, invalid.Changed));
        Assert.Equal(new byte[] { 0xff, 0x00 }, await File.ReadAllBytesAsync(Path("bad.bin")));

        Assert.Equal("invalid_utf8", (await Edit(Path("bad.bin"), "x", "y", new string('a', 64))).Code);
        Assert.Equal("invalid_path", (await Edit("/etc/hostname", "x", "y", new string('a', 64))).Code);
        Assert.Equal("path_outside_workspace", (await Edit("../bad", "x", "y", new string('a', 64))).Code);
    }

    [Theory]
    [InlineData(false, "exact_revision")]
    [InlineData(true, "unique_relocation")]
    public async Task EditRevalidationDetectsDeterministicConcurrentChangeWithoutOverwrite(
        bool staleExpectedHash,
        string expectedStrategy)
    {
        var relativePath = $"race-{staleExpectedHash}.txt";
        var path = Path(relativePath);
        await File.WriteAllTextAsync(path, "before target after", new UTF8Encoding(false));
        var before = await File.ReadAllBytesAsync(path);
        var expectedHash = staleExpectedHash ? Sha(Encoding.UTF8.GetBytes("stale")) : Sha(before);

        var result = await FileTools.EditAsync(
            new FileTools.EditFileArguments(relativePath, [new("target", "replacement")], expectedHash),
            _workspace,
            beforeRevalidation: () => File.WriteAllTextAsync(path, "external change", new UTF8Encoding(false)));

        Assert.Equal(("conflict", "race_conflict", expectedStrategy, false),
            (result.Outcome, result.Code, result.Strategy, result.Changed));
        Assert.Equal("external change", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.EnumerateFiles(_workspace, ".*.tmp"));
        AssertNoStagedFiles();
    }

    [Fact]
    public async Task EditRevalidationRejectsAConcurrentSymlinkSubstitution()
    {
        var path = Path("edit-link-race.txt");
        await File.WriteAllTextAsync(path, "before target after", new UTF8Encoding(false));
        var before = await File.ReadAllBytesAsync(path);
        var privateDirectory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "harness-edit-private", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(privateDirectory);
        var privateFile = System.IO.Path.Combine(privateDirectory, "auth.json");
        await File.WriteAllTextAsync(privateFile, "private-state", new UTF8Encoding(false));
        try
        {
            var result = await FileTools.EditAsync(
                new FileTools.EditFileArguments(
                    "edit-link-race.txt", [new("target", "replacement")], Sha(before)),
                _workspace,
                beforeRevalidation: () =>
                {
                    File.Delete(path);
                    File.CreateSymbolicLink(path, privateFile);
                    return Task.CompletedTask;
                });

            Assert.Equal(("error", "race_conflict", false),
                (result.Outcome, result.Code, result.Changed));
            Assert.Equal("private-state", await File.ReadAllTextAsync(privateFile));
            Assert.Empty(Directory.EnumerateFiles(_workspace, ".*.tmp"));
            AssertNoStagedFiles();
        }
        finally
        {
            Directory.Delete(privateDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task CreateCreatesNestedParentsAndReturnsExactPayload()
    {
        var content = "héllo\n";
        var result = await Create("nested/deeper/new.txt", content);

        var bytes = Encoding.UTF8.GetBytes(content);
        Assert.Equal(("success", "written", "created", (long?)bytes.Length, Sha(bytes)),
            (result.Outcome, result.Code, result.Operation, result.BytesWritten, result.Sha256));
        Assert.Null(result.CurrentSha256);
        Assert.Equal(content, await File.ReadAllTextAsync(Path("nested/deeper/new.txt")));
        Assert.Empty(Directory.EnumerateFiles(Path("nested/deeper"), ".*.tmp"));
        AssertNoStagedFiles();
    }

    // file_create on a filesystem that refuses rename flags (a worktree on an NFS share answers RENAME_NOREPLACE with
    // EINVAL) creates the file instead of reporting a conflict, and still never replaces one.
    [Fact]
    public async Task CreateWorksWhereRenameFlagsAreRefused()
    {
        WorkspaceFileSystem.RenameForTesting.Value = WorkspaceFileSystem.RefuseRenameFlags;
        try
        {
            var result = await Create("share/new.txt", "on the share");
            Assert.Equal(("success", "written", "created"), (result.Outcome, result.Code, result.Operation));
            Assert.Equal("on the share", await File.ReadAllTextAsync(Path("share/new.txt")));
            var again = await Create("share/new.txt", "again");
            Assert.Equal(("conflict", "already_exists"), (again.Outcome, again.Code));
            Assert.Equal("on the share", await File.ReadAllTextAsync(Path("share/new.txt")));
            AssertNoStagedFiles();
        }
        finally { WorkspaceFileSystem.RenameForTesting.Value = null; }
    }

    [Fact]
    public async Task CreateSupportsTheLinuxMaximumFileNameLength()
    {
        var fileName = new string('f', 255);

        var result = await Create(fileName, "content");

        Assert.Equal(("success", "written"), (result.Outcome, result.Code));
        Assert.Equal("content", await File.ReadAllTextAsync(Path(fileName)));
        Assert.Empty(Directory.EnumerateFiles(_workspace, ".*.tmp"));
        AssertNoStagedFiles();
    }

    [Fact]
    public async Task CreateOnlyRejectsExistingFileAndExactShaReplacementSucceeds()
    {
        await File.WriteAllTextAsync(Path("replace.txt"), "old", new UTF8Encoding(false));
        var old = await File.ReadAllBytesAsync(Path("replace.txt"));

        var createOnly = await Create("replace.txt", "must not replace");
        Assert.Equal(("conflict", "already_exists", Sha(old), (string?)null),
            (createOnly.Outcome, createOnly.Code, createOnly.CurrentSha256, createOnly.Operation));
        Assert.Equal(old, await File.ReadAllBytesAsync(Path("replace.txt")));

        var replacement = await Create("replace.txt", "final", Sha(old));

        Assert.Equal(("success", "written", "replaced", Sha(old), Sha(Encoding.UTF8.GetBytes("final"))),
            (replacement.Outcome, replacement.Code, replacement.Operation,
                replacement.CurrentSha256, replacement.Sha256));
        Assert.Equal("final", await File.ReadAllTextAsync(Path("replace.txt")));
        using var receipt = JsonDocument.Parse(FileTools.ProviderContent(replacement));
        Assert.Equal(old.LongLength, receipt.RootElement.GetProperty("old_bytes").GetInt64());
        Assert.Equal(5, receipt.RootElement.GetProperty("bytes_written").GetInt64());
    }

    [Fact]
    public async Task CreateExpectedHashRequiresExistingExactRevisionAndNeverFallsBack()
    {
        var expected = new string('a', 64);
        var missing = await Create("missing.txt", "new", expected);
        Assert.Equal(("conflict", "stale_sha", (string?)null),
            (missing.Outcome, missing.Code, missing.CurrentSha256));
        Assert.False(File.Exists(Path("missing.txt")));

        var nestedMissing = await Create("not-created/also-missing.txt", "new", expected);
        Assert.Equal(("conflict", "stale_sha"), (nestedMissing.Outcome, nestedMissing.Code));
        Assert.False(Directory.Exists(Path("not-created")));

        await File.WriteAllTextAsync(Path("stale.txt"), "current", new UTF8Encoding(false));
        var before = await File.ReadAllBytesAsync(Path("stale.txt"));
        var stale = await Create("stale.txt", "replacement", expected);
        Assert.Equal(("conflict", "stale_sha", Sha(before)),
            (stale.Outcome, stale.Code, stale.CurrentSha256));
        Assert.Equal(before, await File.ReadAllBytesAsync(Path("stale.txt")));
    }

    [Fact]
    public async Task CreateRejectsInvalidUtf8ExistingTargetAndInvalidPaths()
    {
        await File.WriteAllBytesAsync(Path("bad.bin"), [0xff, 0x00]);
        var before = await File.ReadAllBytesAsync(Path("bad.bin"));
        var invalid = await Create("bad.bin", "text", Sha(before));
        Assert.Equal(("error", "invalid_utf8", Sha(before)),
            (invalid.Outcome, invalid.Code, invalid.CurrentSha256));
        Assert.Equal(before, await File.ReadAllBytesAsync(Path("bad.bin")));

        Directory.CreateDirectory(Path("directory"));
        Assert.Equal("already_exists", (await Create(Path("bad.bin"), "x")).Code);
        Assert.Equal("invalid_path", (await Create("/etc/harness-file-tool-test", "x")).Code);
        Assert.Equal("path_outside_workspace", (await Create("../bad", "x")).Code);
        Assert.Equal("not_file", (await Create("directory", "x")).Code);
    }

    [Fact]
    public async Task CreateRejectsSymlinkTargetsAndParents()
    {
        if (OperatingSystem.IsWindows()) return;
        var outside = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"harness-file-tools-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        try
        {
            await File.WriteAllTextAsync(System.IO.Path.Combine(outside, "target.txt"), "outside");
            File.CreateSymbolicLink(Path("file-link"), System.IO.Path.Combine(outside, "target.txt"));
            Directory.CreateSymbolicLink(Path("dir-link"), outside);

            Assert.Equal("invalid_path", (await Create("file-link", "changed")).Code);
            Assert.Equal("invalid_path", (await Create("dir-link/new.txt", "changed")).Code);
            Assert.Equal("outside", await File.ReadAllTextAsync(System.IO.Path.Combine(outside, "target.txt")));
            Assert.False(File.Exists(System.IO.Path.Combine(outside, "new.txt")));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task CreateRaceConflictCleansTempAndDoesNotOverwriteConcurrentChange()
    {
        var path = Path("write-race.txt");
        await File.WriteAllTextAsync(path, "before", new UTF8Encoding(false));

        var result = await FileTools.CreateAsync(
            new FileTools.CreateFileArguments("write-race.txt", "replacement", Sha(
                await File.ReadAllBytesAsync(path))),
            _workspace,
            beforePublish: () => File.WriteAllTextAsync(path, "external change", new UTF8Encoding(false)));

        Assert.Equal(("conflict", "race_conflict"), (result.Outcome, result.Code));
        Assert.Equal("external change", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.EnumerateFiles(_workspace, ".*.tmp"));
        AssertNoStagedFiles();
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("replace")]
    [InlineData("create")]
    public async Task PublicationNeverReportsPreparedBytesForASubstitutedRegularStagingFile(string operation)
    {
        const string relativePath = "regular-staging-substitution.txt";
        var path = Path(relativePath);
        var before = Encoding.UTF8.GetBytes("before target after");
        var prepared = Encoding.UTF8.GetBytes("before prepared after");
        if (operation != "create") await File.WriteAllBytesAsync(path, before);
        var substitutedRegularFile = false;
        var hookRan = false;
        Task SubstituteVisibleStagingFile()
        {
            // The hooks run after the prepared file is staged and before publication. A
            // workspace writer (any sandboxed command) can replace every name it can see;
            // a protected source has no name inside the workspace, and the publication
            // oracle below is the same in either case.
            hookRan = true;
            var staging = Directory.EnumerateFiles(_workspace, "*.tmp", SearchOption.AllDirectories).SingleOrDefault();
            if (staging is not null)
            {
                File.Delete(staging);
                // Same length, valid UTF-8, different regular inode and bytes:
                // neither a file-kind nor a size check can establish ownership.
                File.WriteAllBytes(staging, Enumerable.Repeat((byte)'!', prepared.Length).ToArray());
                substitutedRegularFile = true;
            }
            // The prepared bytes are staged beside the root, outside the workspace subtree.
            var protectedStaging = System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(_workspace)!, WorkspaceFileSystem.PublicationStagingDirectoryName);
            Assert.Contains(Directory.EnumerateFiles(protectedStaging),
                file => File.ReadAllBytes(file).AsSpan().SequenceEqual(prepared));
            return Task.CompletedTask;
        }

        string outcome;
        string code;
        string? reportedHash;
        if (operation == "edit")
        {
            var result = await FileTools.EditAsync(
                new FileTools.EditFileArguments(relativePath, [new("target", "prepared")], Sha(before)),
                _workspace, beforeRevalidation: SubstituteVisibleStagingFile);
            (outcome, code, reportedHash) = (result.Outcome, result.Code, result.NewSha256);
        }
        else
        {
            var result = await FileTools.CreateAsync(
                new FileTools.CreateFileArguments(relativePath, Encoding.UTF8.GetString(prepared),
                    operation == "replace" ? Sha(before) : null),
                _workspace, beforePublish: SubstituteVisibleStagingFile);
            (outcome, code, reportedHash) = (result.Outcome, result.Code, result.Sha256);
        }

        Assert.True(hookRan);
        Assert.False(substitutedRegularFile, "The staged file had a name inside the workspace.");
        if (outcome == "success")
        {
            var actual = await File.ReadAllBytesAsync(path);
            Assert.True(Sha(actual) == reportedHash,
                $"{operation} reported prepared sha256 {reportedHash}, but published {Sha(actual)}; " +
                $"the existing hook substituted a same-length regular staging file: {substitutedRegularFile}.");
            Assert.Equal(prepared, actual);
        }
        else
        {
            Assert.Equal("race_conflict", code);
            if (operation == "create") Assert.False(File.Exists(path));
            else Assert.Equal(before, await File.ReadAllBytesAsync(path));
        }
        Assert.Empty(Directory.EnumerateFiles(_workspace, ".harness-*.tmp"));
        AssertNoStagedFiles();
    }

    [Fact]
    public async Task CreateRevalidationRejectsAConcurrentSymlinkSubstitution()
    {
        var path = Path("create-link-race.txt");
        await File.WriteAllTextAsync(path, "before", new UTF8Encoding(false));
        var before = await File.ReadAllBytesAsync(path);
        var privateDirectory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "harness-create-private", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(privateDirectory);
        var privateFile = System.IO.Path.Combine(privateDirectory, "auth.json");
        await File.WriteAllTextAsync(privateFile, "private-state", new UTF8Encoding(false));
        try
        {
            var result = await FileTools.CreateAsync(
                new FileTools.CreateFileArguments(
                    "create-link-race.txt", "replacement", Sha(before)),
                _workspace,
                beforePublish: () =>
                {
                    File.Delete(path);
                    File.CreateSymbolicLink(path, privateFile);
                    return Task.CompletedTask;
                });

            Assert.Equal(("conflict", "race_conflict"), (result.Outcome, result.Code));
            Assert.Equal("private-state", await File.ReadAllTextAsync(privateFile));
            Assert.Empty(Directory.EnumerateFiles(_workspace, ".*.tmp"));
            AssertNoStagedFiles();
        }
        finally
        {
            Directory.Delete(privateDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task CreateRevalidationRejectsAConcurrentParentDirectorySubstitution()
    {
        var parent = Path("parent-race");
        var movedParent = Path("parent-race-moved");
        Directory.CreateDirectory(parent);

        var result = await FileTools.CreateAsync(
            new FileTools.CreateFileArguments("parent-race/new.txt", "replacement", null),
            _workspace,
            beforePublish: () =>
            {
                Directory.Move(parent, movedParent);
                Directory.CreateDirectory(parent);
                return Task.CompletedTask;
            });

        Assert.Equal(("conflict", "race_conflict"), (result.Outcome, result.Code));
        Assert.False(File.Exists(Path("parent-race/new.txt")));
        Assert.False(File.Exists(Path("parent-race-moved/new.txt")));
        Assert.Empty(Directory.EnumerateFiles(movedParent, ".*.tmp"));
        AssertNoStagedFiles();
    }

    [Fact]
    public async Task CompletedWritesReleaseCanonicalPathLocks()
    {
        for (var index = 0; index < 100; index++)
            Assert.Equal("success", (await Create($"lock-{index}.txt", "content")).Outcome);

        Assert.Equal(0, FileTools.PathLockCount(_workspace));
    }

    [Fact]
    public async Task CancelledWaiterReleasesItsReferenceWithoutRetiringActivePathLock()
    {
        var path = Path("cancelled-waiter.txt");
        await File.WriteAllTextAsync(path, "before target", new UTF8Encoding(false));
        var before = await File.ReadAllBytesAsync(path);
        var enteredWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var writeTask = FileTools.CreateAsync(
            new FileTools.CreateFileArguments("cancelled-waiter.txt", "written", Sha(before)),
            _workspace,
            beforePublish: async () =>
            {
                enteredWrite.SetResult();
                await releaseWrite.Task;
            });
        await enteredWrite.Task;

        using var cancellation = new CancellationTokenSource();
        var editTask = FileTools.EditAsync(
            new FileTools.EditFileArguments("cancelled-waiter.txt", [new("target", "changed")], Sha(before)),
            _workspace,
            cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => editTask);
        Assert.Equal(1, FileTools.PathLockCount(_workspace));

        releaseWrite.SetResult();
        Assert.Equal("success", (await writeTask).Outcome);
        Assert.Equal(0, FileTools.PathLockCount(_workspace));
    }

    [Fact]
    public async Task CreateAndEditSerializeOnTheSameCanonicalPathLock()
    {
        var path = Path("shared-lock.txt");
        await File.WriteAllTextAsync(path, "before target", new UTF8Encoding(false));
        var before = await File.ReadAllBytesAsync(path);
        var enteredWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var writeTask = FileTools.CreateAsync(
            new FileTools.CreateFileArguments("shared-lock.txt", "written", Sha(before)),
            _workspace,
            beforePublish: async () =>
            {
                enteredWrite.SetResult();
                await releaseWrite.Task;
            });
        await enteredWrite.Task;
        var editTask = Edit("shared-lock.txt", "target", "changed", Sha(before));
        await Task.Delay(50);
        Assert.False(editTask.IsCompleted);

        releaseWrite.SetResult();
        var write = await writeTask;
        var edit = await editTask;
        Assert.Equal("success", write.Outcome);
        Assert.Equal(("conflict", "missing_match"), (edit.Outcome, edit.Code));
        Assert.Equal("written", await File.ReadAllTextAsync(path));
    }

    private async Task<FileTools.ReadFileResult> Read(string path) => await FileTools.ReadAsync(
        new FileTools.ReadFileArguments(path, 1, null), _workspace);

    private async Task<FileTools.EditFileResult> Edit(
        string path, string oldText, string newText, string expectedHash) => await FileTools.EditAsync(
        new FileTools.EditFileArguments(path, [new(oldText, newText)], expectedHash), _workspace);

    private async Task<FileTools.CreateFileResult> Create(
        string path, string content, string? expectedHash = null) => await FileTools.CreateAsync(
        new FileTools.CreateFileArguments(path, content, expectedHash), _workspace);

    private string Path(string relative) => System.IO.Path.Combine(_workspace, relative);

    // Publication stages files in the protected sibling of the root; nothing may be left there
    // once an operation has returned.
    private void AssertNoStagedFiles()
    {
        var staging = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(_workspace)!,
            WorkspaceFileSystem.PublicationStagingDirectoryName);
        if (Directory.Exists(staging)) Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
    }
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
