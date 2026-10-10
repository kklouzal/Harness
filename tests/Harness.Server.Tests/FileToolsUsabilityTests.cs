using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// Regressions for the 2026-10-10 production tool-failure audit: each test drives the real
// parser and file operation with the argument shapes models actually sent, and checks that
// the result either succeeds without a fabricated value or says exactly how to succeed next.
public sealed class FileToolsUsabilityTests : IDisposable
{
    private readonly string _workspace = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "harness-file-usability", Guid.NewGuid().ToString("D"));

    public FileToolsUsabilityTests() => Directory.CreateDirectory(_workspace);

    [Fact]
    public async Task EditWithoutExpectedHashReplacesOneUniqueExactMatch()
    {
        await File.WriteAllTextAsync(Path("app.js"), "const a = 1;\nconst b = 2;\n", new UTF8Encoding(false));

        using var result = await EditJson(new { path = "app.js", old_text = "const b = 2;", new_text = "const b = 3;" });

        Assert.Equal(("success", "edited"), (Text(result, "outcome"), Text(result, "code")));
        Assert.Equal("unique_match", Text(result, "strategy"));
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("expected_sha256").ValueKind);
        Assert.Equal("const a = 1;\nconst b = 3;\n", await File.ReadAllTextAsync(Path("app.js")));
    }

    [Fact]
    public void StrictRevisionMatchingStillRequiresTheHashItChecks()
    {
        Assert.False(FileTools.TryParseEditArguments(
            "{\"path\":\"x\",\"old_text\":\"a\",\"new_text\":\"b\",\"require_sha256_match\":true}",
            out var arguments, out var error));
        Assert.Null(arguments);
        Assert.Contains("expected_sha256", error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("file_edit", "{\"path\":\"x\",\"old_text\":\"a\",\"new_text\":\"b\",\"expected_sha256\":\"c1ef6e858cc8e883713c94bcc83f3bec4a898113a844320e652ad512\"}")]
    [InlineData("file_edit", "{\"path\":\"x\",\"old_text\":\"a\",\"new_text\":\"b\",\"expected_sha256\":\"0000000000000000000000000000000000000000000000000000000000000000000\"}")]
    [InlineData("file_create", "{\"path\":\"x\",\"content\":\"b\",\"expected_sha256\":\"abc\"}")]
    public void MalformedHashErrorsNameTheSourceAndAllowOmission(string tool, string json)
    {
        var parsed = tool == FileTools.EditName
            ? FileTools.TryParseEditArguments(json, out _, out var error)
            : FileTools.TryParseCreateArguments(json, out _, out error);

        Assert.False(parsed);
        Assert.Contains("file_read", error, StringComparison.Ordinal);
        Assert.Contains("omit", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingMatchReportsAnEditThatAlreadyAppearsApplied()
    {
        await File.WriteAllTextAsync(Path("game.ts"), "export const speed = 4;\nexport const lives = 3;\n",
            new UTF8Encoding(false));
        var before = await File.ReadAllBytesAsync(Path("game.ts"));

        using var result = await EditJson(new
        {
            path = "game.ts",
            old_text = "export const lives = 2;",
            new_text = "export const lives = 3;",
            expected_sha256 = Sha(Encoding.UTF8.GetBytes("an older revision"))
        });

        Assert.Equal(("conflict", "missing_match"), (Text(result, "outcome"), Text(result, "code")));
        Assert.StartsWith("old_text was not found", Text(result, "error"), StringComparison.Ordinal);
        Assert.Contains("new_text already occurs at line 2", Text(result, "hint"), StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(Path("game.ts")));
    }

    [Fact]
    public async Task MissingMatchShowsExactLinesThatDifferOnlyInWhitespaceWithoutApplyingThem()
    {
        const string content = "def f():\n\tif ready:\r\n\t\treturn 1\n";
        await File.WriteAllTextAsync(Path("f.py"), content, new UTF8Encoding(false));

        using var result = await EditJson(new
        {
            path = "f.py",
            old_text = "if ready:\n        return 1",
            new_text = "if ready:\n        return 2"
        });

        Assert.Equal(("conflict", "missing_match"), (Text(result, "outcome"), Text(result, "code")));
        var hint = Text(result, "hint");
        Assert.Contains("Lines 2-3", hint, StringComparison.Ordinal);
        Assert.Contains("\tif ready:\r\n\t\treturn 1", hint, StringComparison.Ordinal);
        // Indentation can be semantic; the near match is reported, never applied.
        Assert.Equal(content, await File.ReadAllTextAsync(Path("f.py")));
    }

    [Fact]
    public async Task MissingMatchReportsWhereOldTextFirstDiverges()
    {
        await File.WriteAllTextAsync(Path("notes.md"),
            "# Notes\n- bg probe job 6f9323e1 (event-latency sample; append next turn)\n- end\n",
            new UTF8Encoding(false));

        using var result = await EditJson(new
        {
            path = "notes.md",
            old_text = "- bg probe job 6f9323e1 (event-latency sample; append next turn).",
            new_text = "- done"
        });

        var hint = Text(result, "hint");
        Assert.Contains("line 2", hint, StringComparison.Ordinal);
        Assert.Contains("«.»", hint, StringComparison.Ordinal);
        Assert.Contains("«\n- end", hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DuplicateMatchListsTheMatchingLines()
    {
        await File.WriteAllTextAsync(Path("dup.txt"), "x = 1\ny = 2\nx = 1\n", new UTF8Encoding(false));

        using var result = await EditJson(new { path = "dup.txt", old_text = "x = 1", new_text = "x = 9" });

        Assert.Equal(("conflict", "duplicate_match"), (Text(result, "outcome"), Text(result, "code")));
        Assert.Contains("2 times", Text(result, "error"), StringComparison.Ordinal);
        Assert.Contains("lines 1, 3", Text(result, "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EditOfMissingFilePointsToFileCreate()
    {
        using var result = await EditJson(new { path = "new.txt", old_text = "a", new_text = "b" });

        Assert.Equal("not_found", Text(result, "code"));
        Assert.Contains("file_create", Text(result, "error"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CreateConflictsSayExactlyHowToReplaceOrCreate()
    {
        await File.WriteAllTextAsync(Path("index.html"), "<p>old</p>", new UTF8Encoding(false));
        var currentHash = Sha(await File.ReadAllBytesAsync(Path("index.html")));

        using var exists = await CreateJson(new { path = "index.html", content = "<p>new</p>" });
        Assert.Equal("already_exists", Text(exists, "code"));
        Assert.Contains(currentHash, Text(exists, "error"), StringComparison.Ordinal);
        Assert.Contains("expected_sha256", Text(exists, "error"), StringComparison.Ordinal);
        Assert.DoesNotContain("Read the file", Text(exists, "error"), StringComparison.Ordinal);

        using var replaced = await CreateJson(new
        {
            path = "index.html",
            content = "<p>new</p>",
            expected_sha256 = Text(exists, "current_sha256")
        });
        Assert.Equal(("success", "replaced"), (Text(replaced, "outcome"), Text(replaced, "operation")));

        using var missing = await CreateJson(new { path = "missing.html", content = "x", expected_sha256 = currentHash });
        Assert.Equal("stale_sha", Text(missing, "code"));
        Assert.Contains("omit expected_sha256", Text(missing, "error"), StringComparison.Ordinal);
        Assert.False(File.Exists(Path("missing.html")));
    }

    [Fact]
    public async Task AbsolutePathsInsideTheAgentWorkspaceAreMappedWithANote()
    {
        Directory.CreateDirectory(Path("app"));
        await File.WriteAllTextAsync(Path("app/index.html"), "hello\n", new UTF8Encoding(false));
        var execVisible = $"/workspaces/{System.IO.Path.GetFileName(_workspace)}/app/index.html";

        foreach (var absolute in new[] { Path("app/index.html"), execVisible })
        {
            Assert.True(FileTools.TryParseReadArguments(
                JsonSerializer.Serialize(new { path = absolute }), out var read, out var error), error);
            using var readResult = JsonDocument.Parse(FileTools.ProviderContent(
                await FileTools.ReadAsync(read!, _workspace)));
            Assert.Equal(("success", "app/index.html", "hello\n"),
                (Text(readResult, "outcome"), Text(readResult, "path"), Text(readResult, "content")));
            Assert.Contains("workspace-relative", Text(readResult, "note"), StringComparison.Ordinal);
        }

        using var created = await CreateJson(new { path = execVisible.Replace("index.html", "new.css"), content = "a{}" });
        Assert.Equal(("success", "app/new.css"), (Text(created, "outcome"), Text(created, "path")));
        Assert.Equal("a{}", await File.ReadAllTextAsync(Path("app/new.css")));

        using var edited = await EditJson(new { path = execVisible, old_text = "hello", new_text = "bye" });
        Assert.Equal(("success", "app/index.html"), (Text(edited, "outcome"), Text(edited, "path")));
        Assert.NotNull(Text(edited, "note"));

        Assert.True(FileTools.TryParseListArguments(
            JsonSerializer.Serialize(new { path = System.IO.Path.GetDirectoryName(execVisible) }),
            out var list, out var listError), listError);
        using var listed = JsonDocument.Parse(FileTools.ProviderContent(FileTools.List(list!, _workspace)));
        Assert.Equal(("success", "app"), (Text(listed, "outcome"), Text(listed, "path")));

        Assert.True(FileTools.TryParseSearchArguments(
            JsonSerializer.Serialize(new { query = "bye", path = $"/workspaces/{System.IO.Path.GetFileName(_workspace)}" }),
            out var search, out var searchError), searchError);
        using var searched = JsonDocument.Parse(FileTools.ProviderContent(await FileTools.SearchAsync(search!, _workspace)));
        Assert.Equal((".", "app/index.html"),
            (Text(searched, "path"), searched.RootElement.GetProperty("matches")[0].GetProperty("path").GetString()));
    }

    [Fact]
    public async Task AbsolutePathsOutsideTheAgentWorkspaceStayRejectedWithGuidance()
    {
        var self = System.IO.Path.GetFileName(_workspace);
        var other = Guid.NewGuid().ToString("D");
        foreach (var absolute in new[]
                 {
                     "/tmp/scratch.txt", $"/workspaces/{other}/x.txt", $"/workspaces/{self}/../{other}/x.txt",
                     $"/workspaces/{self}x/x.txt", "/app/index.html"
                 })
        {
            using var result = await CreateJson(new { path = absolute, content = "x" });
            Assert.Equal(("error", "invalid_path"), (Text(result, "outcome"), Text(result, "code")));
            Assert.Contains($"/workspaces/{self}", Text(result, "error"), StringComparison.Ordinal);
            Assert.Contains(".tmp/", Text(result, "error"), StringComparison.Ordinal);
            Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("note").ValueKind);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(_workspace));
    }

    [Theory]
    [InlineData("file_read", "{\"path\":\"x\",\"limit\":50}", "start_line, end_line")]
    [InlineData("file_edit", "{\"path\":\"x\",\"old_string\":\"a\",\"new_string\":\"b\"}", "old_text, new_text")]
    [InlineData("file_create", "{\"path\":\"x\",\"contents\":\"a\"}", "path, content, expected_sha256")]
    [InlineData("file_list", "{\"pattern\":\"*.cs\"}", "glob")]
    [InlineData("file_search", "{\"query\":\"x\",\"pattern\":\"*.cs\"}", "glob")]
    public void UnsupportedPropertyErrorsListTheSupportedProperties(string tool, string json, string expected)
    {
        string? error = tool switch
        {
            FileTools.ReadName => FileTools.TryParseReadArguments(json, out _, out var e) ? null : e,
            FileTools.EditName => FileTools.TryParseEditArguments(json, out _, out var e) ? null : e,
            FileTools.CreateName => FileTools.TryParseCreateArguments(json, out _, out var e) ? null : e,
            FileTools.ListName => FileTools.TryParseListArguments(json, out _, out var e) ? null : e,
            _ => FileTools.TryParseSearchArguments(json, out _, out var e) ? null : e
        };

        Assert.NotNull(error);
        Assert.Contains("unsupported property", error, StringComparison.Ordinal);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void ReversedLineRangeExplainsInclusiveLineNumbers()
    {
        Assert.False(FileTools.TryParseReadArguments(
            "{\"path\":\"x\",\"start_line\":40,\"end_line\":20}", out _, out var error));
        Assert.Contains("(20)", error, StringComparison.Ordinal);
        Assert.Contains("(40)", error, StringComparison.Ordinal);
        Assert.Contains("inclusive", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResultsKeepSourceTextLiteralSoOldTextCanBeCopiedExactly()
    {
        const string source = "<div class=\"x\">&amp; 'q' a+b é 中文</div>\n";
        await File.WriteAllTextAsync(Path("page.html"), source, new UTF8Encoding(false));
        Assert.True(FileTools.TryParseReadArguments("{\"path\":\"page.html\"}", out var read, out var error), error);

        var content = FileTools.ProviderContent(await FileTools.ReadAsync(read!, _workspace));

        Assert.Contains("<div class=\\\"x\\\">&amp; 'q' a+b é 中文</div>", content, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u003C", content, StringComparison.Ordinal);
        using var parsed = JsonDocument.Parse(content);
        Assert.Equal(source, parsed.RootElement.GetProperty("content").GetString());
    }

    [Fact]
    public void InvalidJsonErrorsIncludeTheParserReason()
    {
        Assert.False(FileTools.TryParseCreateArguments("{\"path\":\"x\",\"content\":\"a\nb\"}", out _, out var error));
        Assert.Contains("LineNumber", error, StringComparison.Ordinal);
    }

    [Fact]
    public void DeclaredArgumentAliasesMapUnadvertisedNamesOntoAdvertisedProperties()
    {
        foreach (var (definition, aliases) in new[]
                 {
                     (FileTools.ReadToolDefinition, FileTools.ReadArgumentAliases),
                     (FileTools.EditToolDefinition, FileTools.EditArgumentAliases),
                     (FileTools.CreateToolDefinition, FileTools.CreateArgumentAliases),
                     (ExecInteractiveTool.ToolDefinition, ExecInteractiveTool.ArgumentAliases)
                 })
        {
            var properties = definition.InputSchema.GetProperty("properties");
            Assert.NotEmpty(aliases);
            foreach (var (alias, canonical) in aliases)
            {
                Assert.False(properties.TryGetProperty(alias, out _), $"{definition.Name}.{alias} is advertised");
                Assert.True(properties.TryGetProperty(canonical, out _), $"{definition.Name}.{canonical} is not advertised");
            }
        }
    }

    private async Task<JsonDocument> EditJson(object arguments)
    {
        Assert.True(FileTools.TryParseEditArguments(
            JsonSerializer.Serialize(arguments), out var parsed, out var error), error);
        return JsonDocument.Parse(FileTools.ProviderContent(await FileTools.EditAsync(parsed!, _workspace)));
    }

    private async Task<JsonDocument> CreateJson(object arguments)
    {
        Assert.True(FileTools.TryParseCreateArguments(
            JsonSerializer.Serialize(arguments), out var parsed, out var error), error);
        return JsonDocument.Parse(FileTools.ProviderContent(await FileTools.CreateAsync(parsed!, _workspace)));
    }

    private static string? Text(JsonDocument document, string property) =>
        document.RootElement.TryGetProperty(property, out var value) ? value.GetString() : null;

    private string Path(string relative) => System.IO.Path.Combine(_workspace, relative);
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public void Dispose() => Directory.Delete(_workspace, recursive: true);
}
