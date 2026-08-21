using System.Text;
using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class MemoryWikiToolsTests
{
    [Fact]
    public void SearchArguments_AreStrictNormalizedAndBounded()
    {
        Assert.True(MemoryWikiTools.TryParseSearchArguments(
            "{\"query\":\" database authority \",\"limit\":3}", out var arguments, out _));
        Assert.Equal("database authority", arguments!.Query);
        Assert.Equal(3, arguments.Limit);

        Assert.True(MemoryWikiTools.TryParseSearchArguments(
            "{\"query\":\"database\"}", out arguments, out _));
        Assert.Equal(MemoryWikiTools.DefaultLimit, arguments!.Limit);

        Assert.False(MemoryWikiTools.TryParseSearchArguments("{\"query\":\" \"}", out _, out _));
        Assert.False(MemoryWikiTools.TryParseSearchArguments(
            JsonSerializer.Serialize(new { query = new string('q', MemoryWikiTools.MaxQueryLength + 1) }), out _, out _));
        Assert.False(MemoryWikiTools.TryParseSearchArguments("{\"query\":\"ok\",\"limit\":0}", out _, out _));
        Assert.False(MemoryWikiTools.TryParseSearchArguments("{\"query\":\"ok\",\"limit\":21}", out _, out _));
        Assert.False(MemoryWikiTools.TryParseSearchArguments("{\"query\":\"ok\",\"other\":true}", out _, out _));
        Assert.False(MemoryWikiTools.TryParseSearchArguments("{\"query\":\"a\",\"query\":\"b\"}", out _, out _));
    }

    [Theory]
    [InlineData(" Architecture/Database ", "architecture/database")]
    [InlineData("runbooks/postgres-18.4", "runbooks/postgres-18.4")]
    public void GetArguments_RequireAndNormalizeCanonicalPath(string input, string expected)
    {
        Assert.True(MemoryWikiTools.TryParseGetArguments(
            JsonSerializer.Serialize(new { path = input }), out var arguments, out _));
        Assert.Equal(expected, arguments!.Path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("../secret")]
    [InlineData("a/./b")]
    [InlineData("a/../b")]
    [InlineData("a b")]
    [InlineData("a?b")]
    public void Paths_RejectNoncanonicalInputs(string path)
    {
        Assert.False(MemoryWikiTools.TryParseGetArguments(
            JsonSerializer.Serialize(new { path }), out _, out _));
    }

    [Fact]
    public void UpsertArguments_AreStrictAndByteBounded()
    {
        Assert.True(MemoryWikiTools.TryParseUpsertArguments(
            "{\"path\":\" Guides/Start \",\"title\":\" Start here \",\"markdown\":\"# Start\\n\"}",
            out var arguments, out _));
        Assert.Equal("guides/start", arguments!.Path);
        Assert.Equal("Start here", arguments.Title);
        Assert.Equal("# Start\n", arguments.Markdown);

        Assert.False(MemoryWikiTools.TryParseUpsertArguments(
            JsonSerializer.Serialize(new { path = "a", title = " ", markdown = "body" }), out _, out _));
        Assert.False(MemoryWikiTools.TryParseUpsertArguments(
            JsonSerializer.Serialize(new
            {
                path = new string('a', MemoryWikiTools.MaxPathLength + 1), title = "A", markdown = "body"
            }), out _, out _));
        Assert.False(MemoryWikiTools.TryParseUpsertArguments(
            JsonSerializer.Serialize(new { path = "a", title = new string('t', 201), markdown = "body" }), out _, out _));
        Assert.False(MemoryWikiTools.TryParseUpsertArguments(
            JsonSerializer.Serialize(new { path = "a", title = "A", markdown = " \n " }), out _, out _));
        var oversize = new string('\u00e9', MemoryWikiTools.MaxMarkdownBytes / 2 + 1);
        Assert.True(Encoding.UTF8.GetByteCount(oversize) > MemoryWikiTools.MaxMarkdownBytes);
        Assert.False(MemoryWikiTools.TryParseUpsertArguments(
            JsonSerializer.Serialize(new { path = "a", title = "A", markdown = oversize }), out _, out _));
        Assert.False(MemoryWikiTools.TryParseUpsertArguments(
            "{\"path\":\"a\",\"title\":\"A\",\"markdown\":\"body\",\"agentId\":\"x\"}", out _, out _));
    }

    [Fact]
    public void ProviderDefinitionsAreStrictAndDoNotAcceptScopeArguments()
    {
        var definitions = new[]
        {
            MemoryWikiTools.SearchDefinition, MemoryWikiTools.GetDefinition, MemoryWikiTools.UpsertDefinition
        };
        var json = JsonSerializer.Serialize(definitions);
        using var document = JsonDocument.Parse(json);
        var functions = document.RootElement.EnumerateArray()
            .Select(item => item.GetProperty("function"))
            .ToArray();
        Assert.Equal(new[] { "wiki_search", "wiki_get", "wiki_upsert" },
            functions.Select(function => function.GetProperty("name").GetString()));
        Assert.All(functions, function =>
        {
            Assert.True(function.GetProperty("strict").GetBoolean());
            var parameters = function.GetProperty("parameters");
            Assert.False(parameters.GetProperty("additionalProperties").GetBoolean());
            Assert.DoesNotContain(parameters.GetProperty("properties").EnumerateObject(),
                property => property.Name is "agentId" or "ownerUserId");
        });
    }
}
