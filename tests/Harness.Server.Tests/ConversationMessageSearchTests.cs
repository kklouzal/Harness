using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationMessageSearchTests
{
    // What the user types becomes required prefix terms; nothing typed can be tsquery syntax.
    [Theory]
    [InlineData("hotel alfama", "'hotel':* & 'alfama':*")]
    [InlineData("  Lisbon  ", "'lisbon':*")]
    [InlineData("file_read(path) | !x", "'file':* & 'read':* & 'path':* & 'x':*")]
    [InlineData("café 2024 ÜBER", "'café':* & '2024':* & 'über':*")]
    [InlineData("it's", "'it':* & 's':*")]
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
    }
}
