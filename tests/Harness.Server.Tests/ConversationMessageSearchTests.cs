using Xunit;

namespace Harness.Server.Tests;

public sealed class ConversationMessageSearchTests
{
    // What the user types becomes the beginnings of words, all required (MessageWordSearch).
    [Theory]
    [InlineData("hotel alfama", "hotel* alfama*")]
    [InlineData("  Lisbon  ", "Lisbon*")]
    [InlineData("file_read(path) | !x", "file*\nread*\npath*\tfile_read(path* x*")]
    // A file name, path or version is one lexeme of the index: the run also matches as typed.
    [InlineData("Docs/API.md, now", "Docs*\nAPI*\nmd*\tDocs/API.md* now*")]
    [InlineData("/etc/hosts", "etc*\nhosts*\t/etc/hosts*")]
    [InlineData(@"a\b", "a*\nb*\ta\\b*")]
    // A tag or entity is dropped by the parser, so what is left of the run would match on its own.
    [InlineData("<b>bold", "b* bold*")]
    [InlineData("café 2024 ÜBER", "café* 2024* ÜBER*")]
    [InlineData("it's", "it*\ns*\tit's*")]
    public void ASearchKeepsOnlyWords(string text, string expected) =>
        Assert.Equal(expected, ConversationMessageSearch.Search(text));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("!!! & | :* ' \\")]
    public void ThereIsNoSearchWithoutAWord(string text) => Assert.Null(ConversationMessageSearch.Search(text));

    [Fact]
    public void ASearchBoundsItsWords()
    {
        var search = ConversationMessageSearch.Search(string.Join(' ', Enumerable.Range(0, 30).Select(index => $"w{index}")))!;
        Assert.Equal(ConversationMessageSearch.MaxTerms, search.Split(' ').Length);
        search = ConversationMessageSearch.Search(string.Join('.', Enumerable.Range(0, 30).Select(index => $"w{index}")) + " more")!;
        Assert.Equal(ConversationMessageSearch.MaxTerms, search.Split('\t')[0].Split('\n').Length);
        Assert.DoesNotContain("more", search, StringComparison.Ordinal);
        Assert.True(ConversationMessageSearch.MaxTerms <= MessageWordSearch.MaximumWords);
        Assert.True(ConversationMessageSearch.MaxQueryLength <= MessageWordSearch.MaximumPartLength);
    }
}
