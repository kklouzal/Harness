using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// file_read max_bytes and tail_lines: a part that was asked for is a complete answer that says where the rest is, not
// a damaged page; and reading on from next_line or next_byte gives the file exactly.
public sealed class FileReadRangeTests : IDisposable
{
    private readonly string _workspace = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "harness-file-read-range", Guid.NewGuid().ToString("N"));

    public FileReadRangeTests() => Directory.CreateDirectory(_workspace);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PagesOfMaxBytesGiveTheWholeFileInWholeLines(bool numbered)
    {
        var text = string.Concat(Enumerable.Range(1, 60).Select(line => $"line {line} ÄÖ\n")) + "last";
        Write("a.txt", text);
        var read = new StringBuilder();
        for (int? next = 1; next is { } line;)
        {
            var page = await Read(new { path = "a.txt", start_line = line, max_bytes = 64, line_numbers = numbered });
            Assert.Equal("ok", page.GetProperty("code").GetString());
            Assert.False(page.TryGetProperty("content_truncated", out _));
            Assert.False(page.TryGetProperty("warning", out _));
            var content = page.GetProperty("content").GetString()!;
            Assert.DoesNotContain("HARNESS_TRUNCATED", content, StringComparison.Ordinal);
            Assert.InRange(Encoding.UTF8.GetByteCount(content), 1, 64);
            read.Append(numbered ? string.Concat(content.Split('\n').Select(row => row.Length == 0 ? "" : row[(row.IndexOf('\t') + 1)..] + "\n")) : content);
            next = page.TryGetProperty("next_line", out var after) ? after.GetInt32() : null;
            Assert.Equal(next is not null, page.GetProperty("has_more").GetBoolean());
        }
        Assert.Equal(text, numbered ? read.ToString().TrimEnd('\n') : read.ToString());
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("hex")]
    [InlineData("base64")]
    public async Task BytePagesOfMaxBytesContinueExactly(string encoding)
    {
        var text = string.Concat(Enumerable.Repeat("aÄ€😀", 30));
        Write("a.bin", text);
        var bytes = new List<byte>();
        for (int? next = 0; next is { } start;)
        {
            var page = await Read(new { path = "a.bin", start_byte = start, max_bytes = 17, encoding });
            Assert.Equal("ok", page.GetProperty("code").GetString());
            Assert.False(page.TryGetProperty("warning", out _));
            var content = page.GetProperty("content").GetString()!;
            var part = encoding switch
            {
                "hex" => Convert.FromHexString(content),
                "base64" => Convert.FromBase64String(content),
                _ => Encoding.UTF8.GetBytes(content)
            };
            Assert.InRange(part.Length, 1, 17);
            bytes.AddRange(part);
            next = page.TryGetProperty("next_byte", out var after) ? after.GetInt32() : null;
        }
        Assert.Equal(text, Encoding.UTF8.GetString([.. bytes]));
    }

    [Fact]
    public async Task ALineLongerThanMaxBytesReturnsItsStartAndTheByteToContinueAt()
    {
        Write("a.txt", "short\n" + new string('ä', 40) + "\nend\n");
        var page = await Read(new { path = "a.txt", start_line = 2, max_bytes = 21 });
        Assert.Equal(new string('ä', 10), page.GetProperty("content").GetString());
        Assert.Equal(26, page.GetProperty("next_byte").GetInt32());
        Assert.Equal("Line 2 is longer than 21 bytes; this is its start, continue at byte 26.", page.GetProperty("warning").GetString());
        Assert.False(page.TryGetProperty("content_truncated", out _));
        var rest = await Read(new { path = "a.txt", start_byte = 26 });
        Assert.Equal(new string('ä', 30) + "\nend\n", rest.GetProperty("content").GetString());
    }

    [Fact]
    public async Task APageThatHarnessCutsIsStillMarkedAsCut()
    {
        Write("a.txt", string.Concat(Enumerable.Repeat("0123456789\n", 20_000)));
        var page = await Read(new { path = "a.txt" });
        Assert.Equal("truncated", page.GetProperty("code").GetString());
        Assert.True(page.GetProperty("content_truncated").GetBoolean());
        Assert.Contains("HARNESS_TRUNCATED", page.GetProperty("content").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("one\ntwo\nthree\n", 2, "two\nthree\n", 2)]
    [InlineData("one\ntwo\nthree", 2, "two\nthree", 2)]
    [InlineData("one\ntwo\nthree\n", 3, "one\ntwo\nthree\n", 1)]
    [InlineData("one\ntwo\n", 50, "one\ntwo\n", 1)]
    [InlineData("one\n\n\n", 2, "\n\n", 2)]
    [InlineData("one", 1, "one", 1)]
    public async Task TailLinesReturnTheLastLines(string text, int lines, string expected, int firstLine)
    {
        Write("a.log", text);
        var page = await Read(new { path = "a.log", tail_lines = lines });
        Assert.Equal("ok", page.GetProperty("code").GetString());
        Assert.Equal(expected, page.GetProperty("content").GetString());
        Assert.False(page.GetProperty("has_more").GetBoolean());
        Assert.False(page.TryGetProperty("warning", out _));
        var numbered = await Read(new { path = "a.log", tail_lines = lines, line_numbers = true });
        Assert.StartsWith($"{firstLine}\t", numbered.GetProperty("content").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTailOfAnEmptyFileIsEmpty()
    {
        Write("a.log", "");
        var page = await Read(new { path = "a.log", tail_lines = 5 });
        Assert.Equal(("ok", ""), (page.GetProperty("code").GetString(), page.GetProperty("content").GetString()));
    }

    // Far larger than one page, so the end is found without reading from the start.
    [Fact]
    public async Task TheTailOfALargeLogSaysWhichLinesDidNotFit()
    {
        Write("a.log", string.Concat(Enumerable.Range(1, 100_000).Select(line => $"entry {line}\n")));
        var page = await Read(new { path = "a.log", tail_lines = 3, line_numbers = true });
        Assert.Equal("99998\tentry 99998\n99999\tentry 99999\n100000\tentry 100000\n", page.GetProperty("content").GetString());

        var bounded = await Read(new { path = "a.log", tail_lines = 10, max_bytes = 30 });
        Assert.Equal("entry 99999\nentry 100000\n", bounded.GetProperty("content").GetString());
        Assert.Equal("Only the last 2 lines fit 30 bytes; read the earlier ones with start_line=99991, end_line=99998.", bounded.GetProperty("warning").GetString());
        var earlier = await Read(new { path = "a.log", start_line = 99_991, end_line = 99_998 });
        Assert.Equal(string.Concat(Enumerable.Range(99_991, 8).Select(line => $"entry {line}\n")), earlier.GetProperty("content").GetString());
    }

    [Fact]
    public async Task ALastLineLongerThanThePageReturnsItsEnd()
    {
        Write("a.log", "first\n" + new string('ä', 50) + "xyz");
        var page = await Read(new { path = "a.log", tail_lines = 5, max_bytes = 20 });
        Assert.Equal(new string('ä', 8) + "xyz", page.GetProperty("content").GetString());
        Assert.Equal("Line 2 is longer than 20 bytes; this is its end, from byte 90.", page.GetProperty("warning").GetString());
    }

    [Theory]
    [InlineData("""{"path":"a","tail_lines":2,"start_line":1}""", "cannot be combined with 'start_line' or 'end_line'")]
    [InlineData("""{"path":"a","tail_lines":2,"end_line":9}""", "cannot be combined with 'start_line' or 'end_line'")]
    [InlineData("""{"path":"a","tail_lines":2,"start_byte":0}""", "'start_byte' cannot be combined with 'tail_lines'")]
    [InlineData("""{"path":"a","tail_lines":2,"encoding":"hex"}""", "binary encodings cannot be combined with")]
    [InlineData("""{"path":"a","tail_lines":0}""", "tail_lines")]
    [InlineData("""{"path":"a","tail_lines":"2"}""", "tail_lines")]
    [InlineData("""{"path":"a","max_bytes":15}""", "max_bytes")]
    [InlineData("""{"path":"a","max_bytes":131073}""", "max_bytes")]
    [InlineData("""{"path":"a","max_output_tokens":3}""", "file_read argument 'max_output_tokens' must be a whole number from 4 to 32768, about 4 bytes each.")]
    [InlineData("""{"path":"a","max_output_tokens":32769}""", "from 4 to 32768")]
    public void BoundsThatCannotApplyAreRejectedByName(string json, string expected)
    {
        Assert.False(FileTools.TryParseReadArguments(json, out _, out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"path":"a"}""", 131_072)]
    [InlineData("""{"path":"a","max_output_tokens":10}""", 40)]
    [InlineData("""{"path":"a","max_output_tokens":10,"max_bytes":30}""", 30)]
    [InlineData("""{"path":"a","max_bytes":50,"max_output_tokens":10}""", 40)]
    public void ALimitInTokensIsALimitInBytes(string json, int expected)
    {
        Assert.True(FileTools.TryParseReadArguments(json, out var arguments, out var error), error);
        Assert.Equal(expected, arguments!.MaxBytes);
    }

    // A link has the same reason whatever it points to.
    [Theory]
    [InlineData("file")]
    [InlineData("directory")]
    [InlineData("missing")]
    public async Task ALinkIsReportedAsALink(string target)
    {
        Write("file", "x");
        Directory.CreateDirectory(Path("directory"));
        File.CreateSymbolicLink(Path("link"), Path(target));
        var read = await Read(new { path = "link" });
        Assert.Equal("Path contains a symbolic link or reparse point.", read.GetProperty("error").GetString());
    }

    [Fact]
    public void ARecursiveListingLeavesGitAndRuntimeContentsOut()
    {
        foreach (var path in new[] { ".git/objects/aa/1", ".harness/exec-jobs/c/j/stdout.log", "packages/tool/.git/HEAD", "src/.harness/keep.txt", "src/a.cs" })
            Write(path, "12345");
        var listed = FileTools.List(new FileTools.ListFileArguments(".", null, true, true, 100), _workspace);
        var paths = listed.Entries.Select(entry => entry.Path).ToArray();
        Assert.Contains(".git", paths);
        Assert.Contains("packages/tool/.git", paths);
        Assert.Contains("src/.harness/keep.txt", paths);
        Assert.DoesNotContain(paths, path => path.StartsWith(".git/", StringComparison.Ordinal)
            || path.StartsWith("packages/tool/.git/", StringComparison.Ordinal) || path.EndsWith("stdout.log", StringComparison.Ordinal));
        using var provider = JsonDocument.Parse(FileTools.ProviderContent(listed));
        Assert.Contains("runtime directories are left out; list one by its own path.", provider.RootElement.ToString(), StringComparison.Ordinal);
        Assert.Equal(5, Assert.Single(provider.RootElement.GetProperty("entries").EnumerateArray(),
            entry => entry.GetProperty("path").GetString() == "src/a.cs").GetProperty("bytes").GetInt64());

        // The directory itself is listed whole, without a note.
        var git = FileTools.List(new FileTools.ListFileArguments(".git", null, true, true, 100), _workspace);
        Assert.Contains(".git/objects/aa/1", git.Entries.Select(entry => entry.Path));
        Assert.Null(git.Note);
    }

    private async Task<JsonElement> Read(object arguments)
    {
        Assert.True(FileTools.TryParseReadArguments(JsonSerializer.Serialize(arguments), out var parsed, out var error), error);
        return JsonDocument.Parse(FileTools.ProviderContent(await FileTools.ReadAsync(parsed!, _workspace))).RootElement;
    }

    private void Write(string relative, string content)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path(relative))!);
        File.WriteAllText(Path(relative), content, new UTF8Encoding(false));
    }

    private string Path(string relative) => System.IO.Path.Combine(_workspace, relative);

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
