using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// The curator's source tools (docs/design/feedback.md section 7.3): bounded search and read over the snapshot's index only.
public sealed class FeedbackSourceSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"harness-source-{Guid.NewGuid():N}");
    private readonly string _outside = Path.Combine(Path.GetTempPath(), $"harness-outside-{Guid.NewGuid():N}");

    public FeedbackSourceSnapshotTests()
    {
        Write("src/Harness.Server/Feedback/FeedbackEndpoints.cs", "class FeedbackEndpoints\n{\n    // Send feedback route\n    void Map() { }\n}\n");
        Write("web/src/FeedbackDialog.tsx", "export function FeedbackDialog() {\n  return <button>Send feedback</button>\n}\n");
        Write("docs/feedback.md", "# Feedback\n\nPress **Send feedback** to submit it.\n");
        Write("web/src/Many.ts", string.Join("\n", Enumerable.Range(1, 1000).Select(line => $"const needle{line} = 'needle';")));
        Write(FeedbackSourceSnapshot.ManifestName, "commit=0123456789ABCDEF0123456789abcdef01234567\nfiles=4\n");
        Directory.CreateDirectory(_outside);
        File.WriteAllText(Path.Combine(_outside, "secret.txt"), "TOP SECRET token");
        File.CreateSymbolicLink(Path.Combine(_root, "docs", "linked.md"), Path.Combine(_outside, "secret.txt"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "web", "outside"), _outside);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        Directory.Delete(_outside, recursive: true);
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    private static FeedbackSourceSnapshot.SearchArguments Search(string json) =>
        FeedbackSourceSnapshot.TryParseSearch(json, out var arguments, out var error) ? arguments! : throw new InvalidOperationException(error);

    private static FeedbackSourceSnapshot.ReadArguments Read(string json) =>
        FeedbackSourceSnapshot.TryParseRead(json, out var arguments, out var error) ? arguments! : throw new InvalidOperationException(error);

    [Fact]
    public void SearchFindsLiteralTextAndPatternsWithinItsFilters()
    {
        var snapshot = new FeedbackSourceSnapshot(_root);
        Assert.True(snapshot.Available);
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", snapshot.Commit);
        var token = TestContext.Current.CancellationToken;

        var literal = Json(snapshot.Search(Search("""{"query":"send feedback"}"""), token));
        Assert.Equal("ok", literal.GetProperty("status").GetString());
        Assert.Equal(["docs/feedback.md", "src/Harness.Server/Feedback/FeedbackEndpoints.cs", "web/src/FeedbackDialog.tsx"],
            literal.GetProperty("matches").EnumerateArray().Select(match => match.GetProperty("path").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(2, literal.GetProperty("matches").EnumerateArray().Single(match => match.GetProperty("path").GetString() == "web/src/FeedbackDialog.tsx")
            .GetProperty("line").GetInt32());
        Assert.DoesNotContain(Json(snapshot.Search(Search("""{"query":"send feedback","caseSensitive":true}"""), token)).GetProperty("matches").EnumerateArray(),
            match => match.GetProperty("path").GetString()!.EndsWith(".cs", StringComparison.Ordinal));
        Assert.Single(Json(snapshot.Search(Search("""{"query":"Send feedback","path":"web/src/"}"""), token)).GetProperty("matches").EnumerateArray());
        Assert.Single(Json(snapshot.Search(Search("""{"query":"feedback","path":"*.md"}"""), token)).GetProperty("matches").EnumerateArray()
            .Select(match => match.GetProperty("path").GetString()).Distinct());
        Assert.Single(Json(snapshot.Search(Search("""{"query":"class \\w+Endpoints","regex":true}"""), token)).GetProperty("matches").EnumerateArray());

        // Caps: at most maxResults, and truncation is said.
        var capped = Json(snapshot.Search(Search("""{"query":"needle","maxResults":5}"""), token));
        Assert.Equal(5, capped.GetProperty("matches").GetArrayLength());
        Assert.True(capped.GetProperty("truncated").GetBoolean());
        var many = snapshot.Search(Search("""{"query":"needle","maxResults":50}"""), token);
        Assert.True(Encoding.UTF8.GetByteCount(many) <= FeedbackSourceSnapshot.MaximumOutputBytes + 1024);

        // What .NET's non-backtracking engine cannot run is refused with the reason; arguments are bounded.
        Assert.Equal("failed", Json(snapshot.Search(Search("""{"query":"(?<=a)b","regex":true}"""), token)).GetProperty("status").GetString());
        Assert.False(FeedbackSourceSnapshot.TryParseSearch("""{"query":""}""", out _, out _));
        Assert.False(FeedbackSourceSnapshot.TryParseSearch("""{"query":"x","maxResults":51}""", out _, out _));
        Assert.False(FeedbackSourceSnapshot.TryParseSearch("""{"query":"x","shell":"rg"}""", out _, out _));
    }

    [Fact]
    public void ReadReturnsBoundedLineRangesOfIndexedFilesOnly()
    {
        var snapshot = new FeedbackSourceSnapshot(_root);
        var token = TestContext.Current.CancellationToken;
        var read = Json(snapshot.Read(Read("""{"path":"web/src/FeedbackDialog.tsx","startLine":2,"lineCount":1}"""), token));
        Assert.Equal("2:   return <button>Send feedback</button>\n", read.GetProperty("text").GetString());
        Assert.Equal(3, read.GetProperty("totalLines").GetInt32());
        Assert.Equal("Continue with startLine=3.", read.GetProperty("more").GetString());
        // Equivalent spellings of an indexed path resolve; the index is the only way in.
        Assert.Equal("ok", Json(snapshot.Read(Read("""{"path":"./web/src/FeedbackDialog.tsx"}"""), token)).GetProperty("status").GetString());
        var many = Json(snapshot.Read(Read("""{"path":"web/src/Many.ts","lineCount":400}"""), token));
        Assert.Equal(400, many.GetProperty("endLine").GetInt32());
        Assert.False(FeedbackSourceSnapshot.TryParseRead("""{"path":"web/src/Many.ts","lineCount":401}""", out _, out _));
        Assert.Equal("failed", Json(snapshot.Read(Read("""{"path":"web/src/Many.ts","startLine":5000}"""), token)).GetProperty("status").GetString());

        // Traversal is impossible: nothing outside the index is ever opened, symbolic links included.
        foreach (var path in new[] { "../" + Path.GetFileName(_outside) + "/secret.txt", "/etc/passwd", "web/../../etc/passwd", "..\\..\\etc\\passwd",
                     Path.Combine(_outside, "secret.txt"), "docs/linked.md", "web/outside/secret.txt", FeedbackSourceSnapshot.ManifestName })
        {
            var refused = snapshot.Read(Read($$"""{"path":{{JsonSerializer.Serialize(path)}}}"""), token);
            Assert.Equal("failed", Json(refused).GetProperty("status").GetString());
            Assert.DoesNotContain("TOP SECRET", refused, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("TOP SECRET", snapshot.Search(Search("""{"query":"TOP SECRET"}"""), token), StringComparison.Ordinal);
        Assert.False(snapshot.Exists("docs/linked.md"));
        Assert.True(snapshot.Exists("docs/feedback.md"));
    }

    [Fact]
    public void WithoutASnapshotTheToolsSaySo()
    {
        var missing = new FeedbackSourceSnapshot(Path.Combine(_root, "absent"));
        Assert.False(missing.Available);
        Assert.Null(missing.Commit);
        Assert.Equal("failed", Json(missing.Search(Search("""{"query":"x"}"""), TestContext.Current.CancellationToken)).GetProperty("status").GetString());
        // A working-tree build records no commit: the manifest's placeholder is not a commit.
        Write(FeedbackSourceSnapshot.ManifestName, "commit=\nfiles=4\n");
        Assert.Null(new FeedbackSourceSnapshot(_root).Commit);
    }
}
