using Xunit;

namespace Harness.Server.Tests;

public sealed class SpeechEmphasisMarkupTests
{
    private static readonly SpeechEmphasisSettings Settings = new(0.6, 0.75);

    private static string? Render(string text, params double[] scores) =>
        SpeechEmphasisMarkup.Render(text, text.Split(' ').Select((word, index) => new ProviderSpeechWord(word, scores[index])).ToList(), Settings);

    [Theory]
    [InlineData("I said no", new double[] { 0.1, 0.1, 0.7 }, "I said *no*")]
    [InlineData("I said no", new double[] { 0.1, 0.1, 0.8 }, "I said **no**")]
    [InlineData("worda wordb wordc", new double[] { 0.6, 0.65, 0.9 }, "*worda wordb *wordc**")]
    [InlineData("worda wordb wordc", new double[] { 0.9, 0.6, 0.1 }, "**worda* wordb* wordc")]
    [InlineData("a b c d", new double[] { 0.6, 0.9, 0.9, 0.6 }, "*a *b c* d*")]
    [InlineData("a b c", new double[] { 0.9, 0.1, 0.9 }, "**a** b **c**")]
    [InlineData("Saturday, august fifteenth.", new double[] { 0.7, 0.7, 0.2 }, "*Saturday, august* fifteenth.")]
    [InlineData("\"don't\" stop!", new double[] { 0.8, 0.1 }, "\"**don't**\" stop!")]
    [InlineData("pay 2026 now", new double[] { 0.1, 0.8, 0.1 }, "pay **2026** now")]
    [InlineData("cafe\u0301, ok", new double[] { 0.7, 0.1 }, "*cafe\u0301*, ok")]
    public void MarksLevelsAndGroupsNeighbours(string text, double[] scores, string expected)
    {
        var marked = Render(text, scores);
        Assert.Equal(expected, marked);
        Assert.True(SpeechEmphasisMarkup.Marks(marked!, text));
    }

    [Fact]
    public void LeavesThePlainTranscriptWhenNothingCanBeMarked()
    {
        Assert.Null(Render("calm words", 0.1, 0.59));
        Assert.Null(Render("— —", 0.9, 0.9));
        Assert.Null(Render("a *b*", 0.9, 0.9));
        // The words must spell the transcript exactly.
        Assert.Null(SpeechEmphasisMarkup.Render("I  said", [new("I", 0.9), new("said", 0.9)], Settings));
        Assert.Null(SpeechEmphasisMarkup.Render("I said", [new("I", 0.9)], Settings));
        Assert.Null(SpeechEmphasisMarkup.Render("", [], Settings));
    }

    [Fact]
    public void AStrongThresholdBelowTheEmphasisThresholdStillNeedsBoth()
    {
        var settings = new SpeechEmphasisSettings(0.7, 0.5);
        Assert.Equal("x **y**", SpeechEmphasisMarkup.Render("x y", [new("x", 0.6), new("y", 0.7)], settings));
    }

    [Fact]
    public void EveryRenderingIsTheTranscriptPlusBalancedMarks()
    {
        var random = new Random(5);
        string[] vocabulary = ["a", "word,", "(it's", "end.", "—", "42", "Hi!"];
        for (var round = 0; round < 2_000; round++)
        {
            var words = Enumerable.Range(0, random.Next(1, 9))
                .Select(_ => new ProviderSpeechWord(vocabulary[random.Next(vocabulary.Length)], random.NextDouble())).ToList();
            var text = string.Join(' ', words.Select(word => word.Word));
            if (SpeechEmphasisMarkup.Render(text, words, Settings) is not { } marked) continue;
            Assert.True(SpeechEmphasisMarkup.Marks(marked, text));
            Assert.Equal(0, marked.Count(character => character == '*') % 2);
            Assert.True(marked.Length <= text.Length + 4 * words.Count);
        }
    }

    [Fact]
    public void VoiceEnvelopesCarryOnlyMarkupOfTheirOwnTranscript()
    {
        var voice = new ChannelInboundEnvelope("voice:1", "message", "group", new("server", "channel", null),
            "user", null, "utterance", null, "I said no", DateTime.UtcNow, ChannelMode: "voice", ContentMarkup: "I said *no*");
        Assert.Equal("I said *no*", ChannelInboundContract.Validate(voice).ContentMarkup);
        foreach (var invalid in new[] { voice with { ContentMarkup = "I said *yes*" }, voice with { ContentMarkup = "I said no" },
                     voice with { ChannelMode = "text" }, voice with { ContentMarkup = new string('*', 60_001) + "I said no" } })
            Assert.Throws<ChannelProtocolException>(() => ChannelInboundContract.Validate(invalid));
        Assert.Throws<ProviderProtocolException>(() => ProviderSpeechContract.Validate(new ProviderSpeechToTextResult("I said no", null, "I *said* yes")));
    }
}
