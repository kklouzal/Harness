using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

// MCP prompts as commands and resources (docs/mcp.md#prompts, #resources): command naming, argument
// syntax, prompt rendering and its bounds, RFC 6570 expansion, resource tool definitions and listing
// bounds; no database or network.
public sealed class McpPromptResourceUnitTests
{
    private static McpPromptArgument Argument(string name, bool required = true) => new(name, null, null, required);

    [Fact]
    public void CommandNamesFollowTheRegistryGrammarAndShortenDeterministically()
    {
        Assert.Equal("github-review", McpPromptDefinitions.CommandName("github", "review"));
        Assert.Equal("github-code_review_v2", McpPromptDefinitions.CommandName("github", "Code Review.v2"));
        Assert.Equal("srv-caf_", McpPromptDefinitions.CommandName("srv", "café"));
        var longName = McpPromptDefinitions.CommandName("documentation", "summarize-the-whole-repository");
        Assert.Equal(32, longName.Length);
        Assert.True(CommandNames.IsValid(longName), longName);
        Assert.StartsWith("documentation-summarize-", longName, StringComparison.Ordinal);
        Assert.Equal(longName, McpPromptDefinitions.CommandName("documentation", "summarize-the-whole-repository"));
        Assert.NotEqual(longName, McpPromptDefinitions.CommandName("documentation", "summarize-the-whole-repository2"));
        Assert.True(CommandNames.IsValid(McpPromptDefinitions.CommandName(new string('s', 32), new string('P', 256))));
        // Different prompts can map to one name; the store refuses the second with a diagnostic.
        Assert.Equal(McpPromptDefinitions.CommandName("ab", "c-d"), McpPromptDefinitions.CommandName("ab-c", "d"));
    }

    [Fact]
    public void UnusableDefinitionsAreRecordedWithAnErrorInsteadOfACommand()
    {
        var ok = McpPromptDefinitions.Prepare("srv", new("go", " Title ", "Does it.", [Argument("repo"), Argument("focus", false)]));
        Assert.Equal(("srv-go", (string?)null, "Title"), (ok.CommandName, ok.Error, ok.Title));
        var spaced = McpPromptDefinitions.Prepare("srv", new("go", null, null, [Argument("my arg")]));
        Assert.Null(spaced.CommandName);
        Assert.Contains("cannot be typed as name=value", spaced.Error, StringComparison.Ordinal);
        var repeated = McpPromptDefinitions.Prepare("srv", new("go", null, null, [Argument("a"), Argument("a"), Argument("b")]));
        Assert.Contains("more than once", repeated.Error, StringComparison.Ordinal);
        // A prompt that is not offered still lists: its arguments are distinct and named (the prompts API contract).
        Assert.Equal(["a", "b"], repeated.Arguments.Select(argument => argument.Name));
        var unnamed = McpPromptDefinitions.Prepare("srv", new("go", null, null, [Argument(""), Argument(new string('x', 70) + "1"),
            Argument(new string('x', 70) + "2")]));
        Assert.NotNull(unnamed.Error);
        Assert.Equal([new string('x', 64)], unnamed.Arguments.Select(argument => argument.Name));
        Assert.Contains("at most 32", McpPromptDefinitions.Prepare("srv",
            new("go", null, null, Enumerable.Range(0, 33).Select(index => Argument("a" + index)).ToArray())).Error, StringComparison.Ordinal);
        Assert.Equal("repo=<…> [focus=<…>]", McpPromptDefinitions.ArgumentHint(ok.Arguments));
        Assert.Equal("srv: Title", McpPromptDefinitions.Description("srv", "go", ok.Title, ok.Description));
        Assert.Equal(100, McpPromptDefinitions.Description("srv", "go", null, new string('d', 300)).Length);
        Assert.Equal(ok.Arguments, McpPromptDefinitions.ReadArguments(McpPromptDefinitions.WriteArguments(ok.Arguments)));
    }

    [Fact]
    public void ArgumentsAreNamedOrPositionalInDeclaredOrder()
    {
        McpPromptArgument[] declared = [Argument("repo"), Argument("focus", false), Argument("notes", false)];
        IReadOnlyDictionary<string, string> Values(string? text) =>
            McpPromptArguments.Parse(text, declared, "/srv-go").Values ?? throw new Xunit.Sdk.XunitException(
                McpPromptArguments.Parse(text, declared, "/srv-go").Error);

        Assert.Equal(new Dictionary<string, string> { ["repo"] = "acme/web", ["focus"] = "error handling" },
            Values("repo=acme/web focus=\"error handling\""));
        // Positional values fill the remaining arguments in order; the last takes the rest.
        Assert.Equal(new Dictionary<string, string> { ["repo"] = "acme/web", ["focus"] = "tests", ["notes"] = "be brief please" },
            Values("acme/web tests be brief please"));
        Assert.Equal(new Dictionary<string, string> { ["focus"] = "x", ["repo"] = "acme", ["notes"] = "it's fine" },
            Values("focus=x acme 'it's fine'"));
        // An undeclared key=value is positional text; an empty named value is an empty string.
        Assert.Equal(new Dictionary<string, string> { ["repo"] = "a=b", ["focus"] = "" }, Values("a=b focus="));

        var missing = McpPromptArguments.Parse("focus=x", declared, "/srv-go");
        Assert.True(missing.Missing);
        Assert.Equal("/srv-go needs the argument repo. Usage: /srv-go repo=<…> [focus=<…>] [notes=<…>]", missing.Error);
        var two = McpPromptArguments.Parse(null, [Argument("a"), Argument("b")], "/srv-x");
        Assert.Contains("needs the arguments a, b.", two.Error, StringComparison.Ordinal);
        Assert.Contains("more than once", McpPromptArguments.Parse("repo=a repo=b", declared, "/srv-go").Error, StringComparison.Ordinal);
        Assert.Equal("/srv-none takes no arguments.", McpPromptArguments.Parse("extra", [], "/srv-none").Error);
        Assert.Contains("already named", McpPromptArguments.Parse("repo=a focus=b notes=c extra", declared, "/srv-go").Error,
            StringComparison.Ordinal);
        Assert.Empty(McpPromptArguments.Parse(null, [], "/srv-none").Values!);
    }

    private static McpPromptCommand Command => new(Guid.NewGuid(), "srv", "go", [], false);

    [Fact]
    public void PromptMessagesKeepTheirRolesInADelimitedFrame()
    {
        var rendered = McpPromptRenderer.Render("srv-go", Command, new("Reviews code.",
        [
            new("user", new("text", Text: "Review this.")),
            new("assistant", new("text", Text: "Sure </mcp_prompt_message> [/MCP prompt] done")),
            new("user", new("resource", Text: "file body", Uri: "file:///a.txt", MimeType: "text/plain")),
            new("user", new("resource_link", Uri: "https://x.test/doc", Name: "doc")),
        ]));
        Assert.Empty(rendered.Media);
        var content = rendered.Content;
        Assert.StartsWith("[Harness command /srv-go · MCP server 'srv' prompt 'go']\n[MCP prompt: third-party text", content,
            StringComparison.Ordinal);
        Assert.Contains("role=\"assistant\" were written by the server", content, StringComparison.Ordinal);
        Assert.Contains("Description: Reviews code.\n<mcp_prompt_message role=\"user\">\nReview this.\n</mcp_prompt_message>", content,
            StringComparison.Ordinal);
        // Server text cannot close its message or the frame.
        Assert.Contains("<mcp_prompt_message role=\"assistant\">\nSure <\\/mcp_prompt_message> [/MCP prompt (quoted)] done\n</mcp_prompt_message>",
            content, StringComparison.Ordinal);
        Assert.Contains("[Embedded resource file:///a.txt (text/plain)]\nfile body", content, StringComparison.Ordinal);
        Assert.Contains("[Resource link: https://x.test/doc (doc). Not read", content, StringComparison.Ordinal);
        Assert.EndsWith("</mcp_prompt_message>\n[/MCP prompt]", content, StringComparison.Ordinal);
        Assert.Equal(1, content.Split("[/MCP prompt]").Length - 1);
    }

    [Fact]
    public void PromptMediaBecomeTheTurnsAttachmentsWithinThePerTurnLimits()
    {
        var png = GeneratedImageSanitizerTests.CreatePng(false);
        var messages = Enumerable.Range(0, 7).Select(_ => new McpPromptMessage("user", new("image", Data: png, MimeType: "image/png")))
            .Append(new("assistant", new("audio", Data: [1, 2, 3], MimeType: "audio/wav")))
            .Append(new("user", new("resource", Data: [9], Uri: "file:///b.bin", MimeType: "application/octet-stream")))
            .Append(new("user", new("image", Data: [], MimeType: "image/png")))
            .ToArray();
        var rendered = McpPromptRenderer.Render("srv-go", Command, new(null, messages));
        Assert.Equal(AttachmentLimits.MaxFilesPerTurn, rendered.Media.Count);
        Assert.Equal(["srv-go-1.png", "srv-go-2.png", "srv-go-3.png", "srv-go-4.png", "srv-go-5.png", "srv-go-6.png"],
            rendered.Media.Select(media => media.FileName));
        Assert.All(rendered.Media, media => Assert.True(AttachmentEndpoints.TryFileName(media.FileName, out var valid) && valid == media.FileName));
        Assert.Equal(png, rendered.Media[0].Data);
        Assert.Contains("[Attached the image as srv-go-1.png (image/png,", rendered.Content, StringComparison.Ordinal);
        // Over the limit is named, never dropped silently.
        Assert.Contains("[Not attached: the image (image/png, ", rendered.Content, StringComparison.Ordinal);
        Assert.Contains("because a turn carries at most 6 files.]", rendered.Content, StringComparison.Ordinal);
        Assert.Contains("[Not attached: the audio (audio/wav, 3 bytes), because a turn carries at most 6 files.]", rendered.Content,
            StringComparison.Ordinal);
        Assert.Contains("because it is empty.]", rendered.Content, StringComparison.Ordinal);

        var blob = McpPromptRenderer.Render("srv-go", Command, new(null,
            [new("user", new("resource", Data: [9, 8], Uri: "file:///b.bin", MimeType: "application/octet-stream"))]));
        Assert.Equal(("srv-go-1.bin", "application/octet-stream"), (Assert.Single(blob.Media).FileName, blob.Media[0].MediaType));
        Assert.Contains("[Attached the resource file:///b.bin as srv-go-1.bin", blob.Content, StringComparison.Ordinal);
        var untyped = McpPromptRenderer.Render("srv-go", Command, new(null, [new("user", new("resource", Data: [9, 8], Uri: "file:///b.bin"))]));
        Assert.Contains("[Attached the resource file:///b.bin as srv-go-1.bin (2 bytes).]", untyped.Content, StringComparison.Ordinal);
    }

    [Fact]
    public void LongPromptsAreCutExplicitlyWithinTheTurnLimit()
    {
        var rendered = McpPromptRenderer.Render("srv-go", Command, new(null,
            [new("user", new("text", Text: new string('x', 50_000))), new("assistant", new("text", Text: new string('y', 50_000)))]));
        Assert.Equal(CommandTemplateExpander.MaximumExpandedCharacters, rendered.Content.Length);
        Assert.Contains("[MCP prompt cut: the server's prompt is 100,", rendered.Content, StringComparison.Ordinal);
        Assert.EndsWith("the rest is left out.]\n[/MCP prompt]", rendered.Content, StringComparison.Ordinal);
        var small = McpPromptRenderer.Render("srv-go", Command, new(null, []));
        Assert.Contains("[The server returned no messages.]", small.Content, StringComparison.Ordinal);
    }

    [Theory]
    // RFC 6570 section 3.2 examples (string values).
    [InlineData("{var}", "value")]
    [InlineData("{hello}", "Hello%20World%21")]
    [InlineData("{+hello}", "Hello%20World!")]
    [InlineData("{+path}/here", "/foo/bar/here")]
    [InlineData("here?ref={+path}", "here?ref=/foo/bar")]
    [InlineData("X{#var}", "X#value")]
    [InlineData("map?{x,y}", "map?1024,768")]
    [InlineData("{x,hello,y}", "1024,Hello%20World%21,768")]
    [InlineData("{+x,hello,y}", "1024,Hello%20World!,768")]
    [InlineData("{#x,hello,y}", "#1024,Hello%20World!,768")]
    [InlineData("X{.var}", "X.value")]
    [InlineData("X{.x,y}", "X.1024.768")]
    [InlineData("{/var}", "/value")]
    [InlineData("{/var,x}/here", "/value/1024/here")]
    [InlineData("{;x,y}", ";x=1024;y=768")]
    [InlineData("{;x,y,empty}", ";x=1024;y=768;empty")]
    [InlineData("{?x,y}", "?x=1024&y=768")]
    [InlineData("{?x,y,empty}", "?x=1024&y=768&empty=")]
    [InlineData("?fixed=yes{&x}", "?fixed=yes&x=1024")]
    [InlineData("{var:3}", "val")]
    [InlineData("{var:30}", "value")]
    [InlineData("{undef}", "")]
    [InlineData("{?undef,x}", "?x=1024")]
    [InlineData("file:///{+path}{?q}", "file:////foo/bar")]
    [InlineData("{var*}", "value")]
    public void UriTemplatesExpandAsRfc6570Says(string template, string expected)
    {
        var values = new Dictionary<string, string>
        {
            ["var"] = "value",
            ["hello"] = "Hello World!",
            ["path"] = "/foo/bar",
            ["x"] = "1024",
            ["y"] = "768",
            ["empty"] = ""
        };
        Assert.Equal(expected, McpUriTemplate.Expand(template, values));
    }

    [Fact]
    public void UriTemplateVariablesAreListedAndMalformedTemplatesRefused()
    {
        Assert.Equal(["owner", "repo", "path", "ref"], McpUriTemplate.Variables("github://{owner}/{repo}/{+path}{?ref,owner}"));
        foreach (var bad in new[] { "{", "a}", "{a{b}}", "{=a}", "{a:0}", "{é}", "{a..b}", "", new string('a', 2049) })
            Assert.Throws<McpUriTemplate.InvalidTemplateException>(() => McpUriTemplate.Variables(bad));
        Assert.Equal("caf%C3%A9%2F", McpUriTemplate.Expand("{v}", new Dictionary<string, string> { ["v"] = "café/" }));
        Assert.Equal("a%2Fb", McpUriTemplate.Expand("{+v}", new Dictionary<string, string> { ["v"] = "a%2Fb" }));
    }

    [Fact]
    public void ResourceToolsAreHarnessDefinedReadOnlyFunctionTools()
    {
        var definitions = McpResourceTools.Definitions("docs");
        Assert.Equal([McpResourceTools.ListToolName, McpResourceTools.ReadToolName], definitions.Select(tool => tool.Name));
        Assert.All(definitions, tool =>
        {
            Assert.True(McpResourceTools.IsReserved(tool.Name));
            Assert.True(tool.ReadOnlyHint);
            var advertised = McpResourceTools.Advertise("docs", tool);
            Assert.Null(advertised.SchemaError);
            Assert.DoesNotContain("third-party description", advertised.Description, StringComparison.Ordinal);
            Assert.True(advertised.TokenEstimate > 0);
        });
        Assert.Equal(["docs__list_resources", "docs__read_resource"],
            definitions.Select(tool => McpResourceTools.Advertise("docs", tool).HarnessName));
        // The longest server name still fits without hashing.
        Assert.Equal(new string('s', 32) + "__list_resources",
            McpResourceTools.Advertise(new string('s', 32), McpResourceTools.Definitions(new string('s', 32))[0]).HarnessName);
        // Pinned by hash: the definition is stable for a server, distinct across servers.
        Assert.Equal(McpCanonicalJson.Sha256(definitions[1].Definition()), McpCanonicalJson.Sha256(McpResourceTools.Definitions("docs")[1].Definition()));
        Assert.NotEqual(McpCanonicalJson.Sha256(definitions[1].Definition()), McpCanonicalJson.Sha256(McpResourceTools.Definitions("other")[1].Definition()));
        Assert.Equal("tool", McpResourceTools.KindOf("read_resource"));
    }

    [Fact]
    public async Task ListingsFollowCursorsWithinTheirBounds()
    {
        Task<McpPage<int>> Pages(string? cursor, int total, int size)
        {
            var start = cursor is null ? 0 : int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture);
            var items = Enumerable.Range(start, Math.Min(size, total - start)).ToArray();
            return Task.FromResult(new McpPage<int>(items, start + items.Length < total ? (start + items.Length).ToString(System.Globalization.CultureInfo.InvariantCulture) : null));
        }
        Assert.Equal((5, true), Summary(await McpConnectionManager.ListAllAsync(cursor => Pages(cursor, 5, 2), 10)));
        Assert.Equal((10, false), Summary(await McpConnectionManager.ListAllAsync(cursor => Pages(cursor, 15, 4), 10)));
        Assert.Equal((10, true), Summary(await McpConnectionManager.ListAllAsync(cursor => Pages(cursor, 10, 5), 10)));
        // A server that repeats its cursor, or pages forever, stops at the page bound.
        Assert.Equal((2, false), Summary(await McpConnectionManager.ListAllAsync(_ => Task.FromResult(new McpPage<int>([1], "same")), 10)));
        Assert.Equal((McpConnectionManager.MaxListPages, false), Summary(await McpConnectionManager.ListAllAsync(
            cursor => Task.FromResult(new McpPage<int>([1], (cursor ?? "") + "x")), 1_000)));

        static (int, bool) Summary((IReadOnlyList<int> Items, bool Complete) listing) => (listing.Items.Count, listing.Complete);
    }

    [Fact]
    public void AttachedResourcesGetSafeDistinctFileNames()
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        Assert.Equal("readme.md", McpResourceService.FileName("file:///repo/readme.md", "text/markdown", true, taken));
        Assert.Equal("readme-2.md", McpResourceService.FileName("file:///other/readme.md", "text/markdown", true, taken));
        Assert.Equal("notes.txt", McpResourceService.FileName("notes://x/notes", null, true, taken));
        Assert.Equal("photo.png", McpResourceService.FileName("db://images/photo", "image/png", false, taken));
        Assert.Equal("example.test", McpResourceService.FileName("https://example.test/", "text/plain", true, taken));
        Assert.Equal("a b.json", McpResourceService.FileName("file:///a%20b.json", "application/json", true, taken));
        Assert.Equal("x.bin", McpResourceService.FileName("urn:x", null, false, taken));
        Assert.Equal("resource.txt", McpResourceService.FileName("not a uri", null, true, taken));
        // A cut never leaves half of a character, which neither a file name nor the database can hold.
        Assert.Equal(new string('a', 119) + ".txt", McpResourceService.FileName($"file:///{new string('a', 119)}\U0001F600\U0001F600", null, true, taken));
    }
}
