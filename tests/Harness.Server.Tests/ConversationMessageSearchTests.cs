using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationMessageSearchTests
{
    // What the user types becomes required prefix terms; nothing typed can be tsquery syntax.
    [Theory]
    [InlineData("hotel alfama", "'hotel':* & 'alfama':*")]
    [InlineData("  Lisbon  ", "'lisbon':*")]
    [InlineData("file_read(path) | !x", "('file':* & 'read':* & 'path':* | 'file_read(path':*) & 'x':*")]
    // A file name, path or version is one lexeme of the index: the run also matches as typed.
    [InlineData("Docs/API.md, now", "('docs':* & 'api':* & 'md':* | 'docs/api.md':*) & 'now':*")]
    [InlineData("/etc/hosts", "('etc':* & 'hosts':* | '/etc/hosts':*)")]
    [InlineData(@"a\b", @"('a':* & 'b':* | 'a\\b':*)")]
    // A tag or entity is dropped by the parser, so what is left of the run would match on its own.
    [InlineData("<b>bold", "'b':* & 'bold':*")]
    [InlineData("café 2024 ÜBER", "'café':* & '2024':* & 'über':*")]
    [InlineData("it's", "('it':* & 's':* | 'it''s':*)")]
    public void PrefixQueryKeepsOnlyWords(string text, string expected) =>
        Assert.Equal(expected, ConversationMessageSearch.PrefixQuery(text));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("!!! & | :* ' \\")]
    public void PrefixQueryIsNullWithoutAWord(string text) => Assert.Null(ConversationMessageSearch.PrefixQuery(text));

    [Fact]
    public void PrefixQueryBoundsItsTerms()
    {
        var query = ConversationMessageSearch.PrefixQuery(string.Join(' ', Enumerable.Range(0, 30).Select(index => $"w{index}")))!;
        Assert.Equal(ConversationMessageSearch.MaxTerms, query.Split(" & ").Length);
        query = ConversationMessageSearch.PrefixQuery(string.Join('.', Enumerable.Range(0, 30).Select(index => $"w{index}")) + " more")!;
        Assert.Equal(ConversationMessageSearch.MaxTerms, query.Split(" & ").Length);
    }
}
