using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelAgentNameMatcherTests
{
    [Theory]
    [InlineData("Hi, aNN! Please help.", "Ann", true)]
    [InlineData("We are planning today.", "Ann", false)]
    [InlineData("Annette can help.", "Ann", false)]
    [InlineData("Joann can help.", "Ann", false)]
    [InlineData("Ann_2", "Ann", false)]
    [InlineData("2Ann", "Ann", false)]
    [InlineData("Ann\u0301", "Ann", false)]
    [InlineData("\U00010400Ann", "Ann", false)]
    [InlineData("Ann\U00010400", "Ann", false)]
    [InlineData("AnnⅣ", "Ann", false)]
    [InlineData("Annette, then ANN.", "Ann", true)]
    [InlineData("Please help, Ada Lovelace!", "Ada Lovelace", true)]
    [InlineData("Ada, Lovelace", "Ada Lovelace", false)]
    [InlineData("Ada  Lovelace", "Ada Lovelace", false)]
    [InlineData("Hi, Dr. Ada!", "Dr. Ada", true)]
    [InlineData("Tell me, ÉLISE.", "élise", true)]
    [InlineData("Tell me, Elise.", "Élise", false)]
    [InlineData("hello", "", false)]
    [InlineData("", "Ann", false)]
    public void MatchesOnlyTheWholeConfiguredPhrase(string transcript, string name, bool expected)
    {
        Assert.Equal(expected, ChannelAgentNameMatcher.IsPresent(transcript, name));
    }
}
