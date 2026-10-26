using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// file_read line_numbers output and pagination, and did-you-mean suggestions for a missing
// path, through the real parser and ReadAsync.
public sealed class FileReadNavigationTests : IDisposable
{
    private readonly string _workspace = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "harness-file-read-navigation", Guid.NewGuid().ToString("N"));

    public FileReadNavigationTests() => Directory.CreateDirectory(_workspace);

    [Fact]
    public async Task LineNumbersPrefixEachLineWithNumberAndTabWithoutChangingMetadata()
    {
        Write("a.txt", "one\r\n\ttwo\n\nfour");

        var plain = await Read(new { path = "a.txt", start_line = 2 });
        var numbered = await Read(new { path = "a.txt", start_line = 2, line_numbers = true });

        Assert.Equal("\ttwo\n\nfour", plain.Content);
        Assert.Equal("2\t\ttwo\n3\t\n4\tfour", numbered.Content);
        Assert.Equal(
            (plain.ReturnedStartLine, plain.ReturnedEndLine, plain.ReturnedStartByte, plain.ReturnedEndByte, plain.NextLine, plain.Metadata!.Sha256),
            (numbered.ReturnedStartLine, numbered.ReturnedEndLine, numbered.ReturnedStartByte, numbered.ReturnedEndByte, numbered.NextLine, numbered.Metadata!.Sha256));
        using var provider = JsonDocument.Parse(FileTools.ProviderContent(numbered));
        Assert.True(provider.RootElement.GetProperty("line_numbers").GetBoolean());
        Assert.Equal("1\tone\r\n", (await Read(new { path = "a.txt", end_line = 1, line_numbers = true })).Content);
    }

    [Fact]
    public async Task LineNumberPrefixesCountTowardThePageBoundAndContinuationStaysExact()
    {
        // Short lines: the prefixes would push an unnumbered full page over the bound.
        var lines = Enumerable.Range(1, 40_000).Select(index => $"{index % 10}\n").ToArray();
        Write("short.txt", string.Concat(lines));

        var first = await Read(new { path = "short.txt", line_numbers = true });

        Assert.Equal("truncated", first.Code);
        Assert.True(Encoding.UTF8.GetByteCount(first.Content) <= FileTools.MaxReadContentBytes);
        var returned = first.ReturnedEndLine!.Value;
        Assert.Equal(returned + 1, first.NextLine);
        Assert.Equal(returned * 2, first.ReturnedEndByte);
        var expected = string.Concat(Enumerable.Range(1, returned).Select(line => $"{line}\t{line % 10}\n"));
        Assert.Equal(expected, first.Content);

        var second = await Read(new { path = "short.txt", start_line = first.NextLine, line_numbers = true });
        Assert.StartsWith($"{first.NextLine}\t", second.Content, StringComparison.Ordinal);
        Assert.Equal(first.ReturnedEndByte, second.ReturnedStartByte);
    }

    [Fact]
    public async Task LineNumbersOnAnOversizedLineReturnANumberedPrefixAndByteContinuation()
    {
        Write("long.txt", new string('x', FileTools.MaxReadContentBytes + 10) + "\n");

        var result = await Read(new { path = "long.txt", line_numbers = true });

        Assert.Equal("truncated", result.Code);
        Assert.StartsWith("1\t", result.Content, StringComparison.Ordinal);
        Assert.Equal(FileTools.MaxReadContentBytes, Encoding.UTF8.GetByteCount(result.Content));
        Assert.Equal(FileTools.MaxReadContentBytes - 2, result.NextByte);
    }

    [Theory]
    [InlineData("{\"path\":\"x\",\"line_numbers\":true,\"start_byte\":0}")]
    [InlineData("{\"path\":\"x\",\"line_numbers\":true,\"encoding\":\"hex\"}")]
    [InlineData("{\"path\":\"x\",\"line_numbers\":1}")]
    public void LineNumbersAreRejectedOutsideUtf8LineReads(string json)
    {
        Assert.False(FileTools.TryParseReadArguments(json, out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("line_numbers", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingPathSuggestsSameNameCaseAndCloseNamesWithinTheWorkspace()
    {
        Write("src/components/Button.tsx", "x");
        Write("src/Readme.md", "x");
        Write("lib/util.ts", "x");
        Write("node_modules/pkg/Button.tsx", "x");
        Write(".gitignore", "node_modules/\n");

        var moved = await Read(new { path = "src/Button.tsx" });
        Assert.Equal("not_found", moved.Code);
        Assert.Equal(new[] { "src/components/Button.tsx" }, moved.Suggestions);
        Assert.Contains("Did you mean src/components/Button.tsx?", moved.Error, StringComparison.Ordinal);

        Assert.Equal(new[] { "src/Readme.md" }, (await Read(new { path = "src/README.md" })).Suggestions);
        Assert.Equal(new[] { "lib/util.ts" }, (await Read(new { path = "lib/utils.ts" })).Suggestions);
        Assert.Equal(new[] { "lib/util.ts" }, (await Read(new { path = "missing/dir/utill.ts" })).Suggestions);

        var none = await Read(new { path = "nothing-like-this.bin" });
        Assert.Null(none.Suggestions);
        Assert.Equal("File does not exist; use file_list or file_search to find the right path.", none.Error);
        using var provider = JsonDocument.Parse(FileTools.ProviderContent(moved));
        Assert.Equal("src/components/Button.tsx", provider.RootElement.GetProperty("did_you_mean")[0].GetString());
    }

    [Fact]
    public async Task PathsHiddenByReadDenyRulesAreNeverSuggested()
    {
        Write("secrets/api.key", "x");
        Write("public/api.key", "x");
        Assert.True(FileTools.TryParseReadArguments("""{"path":"secret/api.key"}""", out var parsed, out var error), error);

        var open = await FileTools.ReadAsync(parsed!, _workspace);
        Assert.Contains("secrets/api.key", open.Suggestions!);

        var hidden = await FileTools.ReadAsync(parsed!, _workspace,
            hiddenPath: path => path.StartsWith("secrets/", StringComparison.Ordinal));
        Assert.Equal(new[] { "public/api.key" }, hidden.Suggestions);
        Assert.DoesNotContain("secrets/", hidden.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuggestionsAreLimitedAndNeverFollowSymbolicLinks()
    {
        foreach (var directory in new[] { "a", "b", "c", "d" }) Write($"{directory}/config.json", "{}");
        var outside = Directory.CreateTempSubdirectory("harness-suggest-outside-");
        try
        {
            File.WriteAllText(System.IO.Path.Combine(outside.FullName, "config.json"), "{}");
            Directory.CreateSymbolicLink(Path("linked"), outside.FullName);

            var result = await Read(new { path = "config.json" });

            Assert.Equal(FileTools.MaxSuggestions, result.Suggestions!.Count);
            Assert.All(result.Suggestions, suggestion => Assert.DoesNotContain("linked", suggestion, StringComparison.Ordinal));
            Assert.Equal(new[] { "a/config.json", "b/config.json", "c/config.json" }, result.Suggestions);
        }
        finally { outside.Delete(recursive: true); }
    }

    private async Task<FileTools.ReadFileResult> Read(object arguments)
    {
        Assert.True(FileTools.TryParseReadArguments(JsonSerializer.Serialize(arguments), out var parsed, out var error), error);
        return await FileTools.ReadAsync(parsed!, _workspace);
    }

    private void Write(string relative, string content)
    {
        var path = Path(relative);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    private string Path(string relative) => System.IO.Path.Combine(_workspace, relative);

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
