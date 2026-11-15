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
    // Punctuation or spacing the name does not have, between its words, does not name it.
    [InlineData("Ada, Lovelace", "Ada Lovelace", false)]
    [InlineData("Ada  Lovelace", "Ada Lovelace", false)]
    [InlineData("Lovelace Ada", "Ada Lovelace", false)]
    [InlineData("Dr Ada, what time is it?", "Dr. Ada", true)]
    [InlineData("Dr., Ada?", "Dr. Ada", false)]
    [InlineData("ask Dr.Ada now", "Dr. Ada", false)]
    [InlineData("nova 7, status", "Nova-7", true)]
    [InlineData("nova7", "Nova-7", false)]
    [InlineData("the renovation", "Nova", false)]
    // A name of punctuation only is matched as written, as before.
    [InlineData("hello ...", "...", true)]
    [InlineData("hello", "...", false)]
    // Speech-to-text writes possessives and punctuation freely: they still name the agent.
    [InlineData("Claudia's turn to talk", "Claudia", true)]
    [InlineData("is that Claudia’s idea?", "Claudia", true)]
    [InlineData("Claudia'll know", "Claudia", true)]
    [InlineData("ask Claudia.", "Claudia", true)]
    [InlineData("Claudia?!", "Claudia", true)]
    [InlineData("\"Claudia\", she said", "Claudia", true)]
    [InlineData("Dr. Ada's notes", "Dr. Ada", true)]
    [InlineData("Dr Ada's notes", "Dr. Ada", true)]
    [InlineData("Claudias", "Claudia", false)]
    [InlineData("Hi, Dr. Ada!", "Dr. Ada", true)]
    [InlineData("Tell me, ÉLISE.", "élise", true)]
    [InlineData("Tell me, Elise.", "Élise", false)]
    [InlineData("hello", "", false)]
    [InlineData("", "Ann", false)]
    public void MatchesOnlyTheWholeConfiguredPhrase(string transcript, string name, bool expected)
    {
        Assert.Equal(expected, ChannelAgentNameMatcher.IsPresent(transcript, name));
    }

    // A stop command is consumed before the name requirement is asked, so the two need not accept the same
    // utterances. What they must share is the name without its own punctuation, which is how it is said and
    // transcribed: an utterance that stops the bot by that name, said without the stop word, also names it.
    [Theory]
    [InlineData("Dr Ada, stop", "Dr. Ada")]
    [InlineData("hey dr ada stop it", "Dr. Ada")]
    [InlineData("nova 7 stop", "Nova-7")]
    [InlineData("Claudia, stop.", "Claudia")]
    [InlineData("hey Claudia stop it", "Claudia")]
    public void ANameTheStopWordAcceptsAlsoNamesTheAgent(string transcript, string name)
    {
        Assert.True(ChannelVoiceStopWord.IsCommand(transcript, name, ["stop"]));
        Assert.True(ChannelAgentNameMatcher.IsPresent(transcript, name));
    }
}

/// <summary>
/// "Only respond when named" calls for the name used as a call (Audience's rules, guide 0.3), not merely present
/// (docs/channels.md#only-when-addressed).
/// </summary>
public sealed class ChannelAgentNameUseTests
{
    [Theory]
    [InlineData("Claudia, what time is it?", "Claudia", "Called")]
    [InlineData("Hey Claudia play some jazz", "Claudia", "Called")]
    [InlineData("What do you think, Claudia?", "Claudia", "Called")]
    [InlineData("Excuse me Claudia, quick one", "Claudia", "Called")]
    [InlineData("tell Claudia to stop", "Claudia", "Mentioned")]
    [InlineData("Claudia's been weird today", "Claudia", "Mentioned")]
    [InlineData("I was talking to Claudia earlier", "Claudia", "Mentioned")]
    [InlineData("play some jazz Claudia", "Claudia", "Mentioned")]
    [InlineData("play some jazz", "Claudia", "Absent")]
    [InlineData("Claudias", "Claudia", "Absent")]
    // The name's equivalences stay: without its punctuation, and its possessive is still the name (a mention).
    [InlineData("Dr Ada, what time is it?", "Dr. Ada", "Called")]
    [InlineData("ask Dr Ada", "Dr. Ada", "Mentioned")]
    [InlineData("nova 7, status", "Nova-7", "Called")]
    [InlineData("Dr., Ada?", "Dr. Ada", "Absent")]
    // A name with letters outside a-z is read with them (the reference would lose them).
    [InlineData("Élise, bonjour", "Élise", "Called")]
    [InlineData("demande à Élise", "Élise", "Mentioned")]
    [InlineData("Lise, hi", "Élise", "Absent")]
    // A name the rules cannot read at all is called whenever it is present, as before.
    [InlineData("hello ...", "...", "Called")]
    public void ClassifiesHowTheMessageUsesTheName(string text, string name, string expected) =>
        Assert.Equal(Enum.Parse<ChannelNameUse>(expected), ChannelAgentNameMatcher.Classify(text, name));

    // Speech-to-text variants of a one-word name of seven letters or more call the agent in voice (round 35).
    [Theory]
    [InlineData("Gladia, what time is it?", "Claudia", "Called")]
    [InlineData("Laudia, turn it down.", "Claudia", "Called")]
    [InlineData("Play the next one, Baudia.", "Claudia", "Called")]
    [InlineData("hey glaudia play something", "Claudia", "Called")]
    // A variant is never a mention, and a word that is not one does not call.
    [InlineData("tell Gladia to stop", "Claudia", "Absent")]
    [InlineData("Claude, write the tests", "Claudia", "Absent")]
    [InlineData("Claudette, hi", "Claudia", "Absent")]
    [InlineData("Lydia, hi", "Claudia", "Absent")]
    // The name itself is read as before.
    [InlineData("tell Claudia to stop", "Claudia", "Mentioned")]
    [InlineData("Claudia, play it", "Claudia", "Called")]
    // Shorter names and names of several words have no variants; letters outside the basic plane stay in their word.
    [InlineData("Jervis, lights", "Jarvis", "Absent")]
    [InlineData("Organ, lights", "Morgan", "Absent")]
    [InlineData("\U0001D406ladia, hi", "\U0001D402laudia", "Called")]
    [InlineData("Noca, status", "Nova", "Absent")]
    [InlineData("Adda Lovelace, hi", "Ada Lovelace", "Absent")]
    public void ClassifiesSpeechVariantsOfTheName(string text, string name, string expected)
    {
        Assert.Equal(Enum.Parse<ChannelNameUse>(expected), ChannelAgentNameMatcher.Classify(text, name, speech: true));
        // Typed text has no speech-to-text errors: only the name itself counts.
        Assert.Equal(text.Contains(name, StringComparison.OrdinalIgnoreCase) ? Enum.Parse<ChannelNameUse>(expected) : ChannelNameUse.Absent,
            ChannelAgentNameMatcher.Classify(text, name));
    }

    [Theory]
    [InlineData("Gladia", "Claudia", true)]
    [InlineData("GLAUDIA", "Claudia", true)]
    [InlineData("Claudia", "Claudia", false)]
    [InlineData("Claude", "Claudia", false)]
    [InlineData("Claud", "Claudia", false)]
    [InlineData("Cloudiaaa", "Claudia", false)]
    [InlineData("Élisa", "Élise", false)]
    [InlineData("Jervis", "Jarvis", false)]
    [InlineData("Gladia's", "Claudia", false)]
    public void RecognisesSpeechVariants(string word, string name, bool expected) =>
        Assert.Equal(expected, ChannelAgentNameMatcher.IsSpeechVariant(word, name));

    [Fact]
    public void AnUnaddressedMessageRecordsWhetherItMentionedTheName()
    {
        Assert.Equal(ChannelAgentNameMatcher.NameMentionedDetail, ChannelAddressedTurns.UnaddressedDetail("tell Claudia hi", "Claudia"));
        Assert.Null(ChannelAddressedTurns.UnaddressedDetail("hi all", "Claudia"));
        Assert.Null(ChannelAddressedTurns.UnaddressedDetail(null, "Claudia"));
    }
}
