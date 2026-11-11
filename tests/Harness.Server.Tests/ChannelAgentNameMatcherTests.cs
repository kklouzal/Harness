using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelAgentNameMatcherTests
{
    [Theory]
    [InlineData("Hi, aNN! Please help.", "Ann", true)]
    [InlineData("We are planning today.", "Ann", false)]
    [InlineData("Annette can help.", "Ann", false)]
    [InlineData("Joann can help.", "Ann", false)]
    // An underscore, like any punctuation, separates words (the stop word reads it the same way).
    [InlineData("Ann_2", "Ann", true)]
    [InlineData("2Ann", "Ann", false)]
    [InlineData("Ann\u0301", "Ann", false)]
    [InlineData("\U00010400Ann", "Ann", false)]
    [InlineData("Ann\U00010400", "Ann", false)]
    [InlineData("AnnⅣ", "Ann", true)]
    [InlineData("Annette, then ANN.", "Ann", true)]
    [InlineData("Please help, Ada Lovelace!", "Ada Lovelace", true)]
    // Punctuation and spacing between the name's words do not matter: speech-to-text adds and drops them.
    [InlineData("Ada, Lovelace", "Ada Lovelace", true)]
    [InlineData("Ada  Lovelace", "Ada Lovelace", true)]
    [InlineData("Lovelace Ada", "Ada Lovelace", false)]
    [InlineData("Dr Ada, what time is it?", "Dr. Ada", true)]
    [InlineData("Dr., Ada?", "Dr. Ada", true)]
    [InlineData("the renovation", "Nova", false)]
    [InlineData("hello", "...", false)]
    [InlineData("Hi, Dr. Ada!", "Dr. Ada", true)]
    [InlineData("Tell me, ÉLISE.", "élise", true)]
    [InlineData("Tell me, Elise.", "Élise", false)]
    [InlineData("hello", "", false)]
    [InlineData("", "Ann", false)]
    public void MatchesOnlyTheWholeConfiguredPhrase(string transcript, string name, bool expected)
    {
        Assert.Equal(expected, ChannelAgentNameMatcher.IsPresent(transcript, name));
    }

    // The stop word and the name requirement read a name with one tokenizer: what stops the bot by name also names it.
    [Theory]
    [InlineData("Dr Ada, stop", "Dr. Ada")]
    [InlineData("Dr., Ada: stop!", "Dr. Ada")]
    [InlineData("stop, ada   lovelace", "Ada Lovelace")]
    [InlineData("Nova-7 stop", "Nova 7")]
    public void ANameTheStopWordAcceptsAlsoNamesTheAgent(string transcript, string name)
    {
        Assert.True(ChannelVoiceStopWord.IsCommand(transcript, name, ["stop"]));
        Assert.True(ChannelAgentNameMatcher.IsPresent(transcript, name));
    }
}
