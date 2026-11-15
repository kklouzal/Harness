using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The Audience threshold's rule (ChannelAudienceAdmission.Admits, docs/channels.md "Audience threshold"), round 35
/// (review/feature-audit-20261111/audience-r35.md), with the agent's pronouns since round 36 (pronouns-r36.md).
/// </summary>
public sealed class ChannelAudienceRuleTests
{
    private static readonly DateTime At = new(2026, 11, 15, 18, 0, 0, DateTimeKind.Utc);

    private static readonly string[] She = ["she", "her", "hers"];

    private static ShadowScene Scene(string text, ShadowReply? reply = null, IReadOnlyList<ShadowLine>? earlier = null, bool crowded = false,
        string mode = "voice", IReadOnlyList<string>? pronouns = null) =>
        new(mode, "Claudia", "me", text, At, [], earlier ?? [], reply, Crowd: new(null, 0, crowded), AgentPronouns: pronouns ?? She);

    private static ShadowReply Reply(double endedSecondsAgo, string to = "me", bool asked = false, double startedSecondsAgo = 30) =>
        new(to, At.AddSeconds(-endedSecondsAgo), At.AddSeconds(-startedSecondsAgo), asked);

    [Theory]
    [InlineData(0.96, true, 0.95, true)]
    [InlineData(0.95, true, 0.95, true)]
    [InlineData(0.94, true, 0.95, false)]
    [InlineData(0.99, false, 0.95, false)]
    public void TheAgentMustBeTopAtOrAboveTheThreshold(double probability, bool top, double threshold, bool expected) =>
        Assert.Equal(expected, ChannelAudienceAdmission.Admits(Scene("Could you dim the lamp?"), probability, top, threshold));

    [Fact]
    public void ACrowdedRoomNeverAdmits() =>
        Assert.False(ChannelAudienceAdmission.Admits(Scene("Could you dim the lamp?", crowded: true), 1, true, 0.95));

    [Theory]
    [InlineData("I said she didn't understand.", false)]
    [InlineData("Ask her about it.", false)]
    [InlineData("She's right, you know.", true)]
    [InlineData("Shell out for it.", true)]
    public void ALineAboutHerWithoutAYouIsNotForHer(string text, bool expected)
    {
        Assert.Equal(expected, ChannelAudienceAdmission.Admits(Scene(text), 0.999, true, 0.95));
        // Measured in voice only: text keeps the threshold alone.
        Assert.True(ChannelAudienceAdmission.Admits(Scene(text, mode: "text"), 0.999, true, 0.95));
    }

    [Theory]
    [InlineData("I said she didn't understand.")]
    [InlineData("Ask her about it.")]
    [InlineData("She did it herself.")]
    public void AnAgentWithoutPronounsHasNoThirdPersonCheck(string text) =>
        Assert.True(ChannelAudienceAdmission.Admits(Scene(text, pronouns: []), 0.999, true, 0.95));

    [Theory]
    [InlineData("he, him, his", "Ask him about it.", false)]
    [InlineData("he, him, his", "He did it himself.", false)]
    [InlineData("he, him, his", "That one is HIS.", false)]
    [InlineData("he, him, his", "He's right, you know.", true)]
    [InlineData("he, him, his", "Ask her about it.", true)]
    [InlineData("he, him, his", "The hero's journey, whichever.", true)]
    [InlineData("they, them, theirs", "They said so.", false)]
    [InlineData("they, them, theirs", "Leave it to them.", false)]
    [InlineData("they, them, theirs", "They did it themselves.", false)]
    [InlineData("they, them, theirs", "They taught themself.", false)]
    [InlineData("they, them, theirs", "Then the theme changed.", true)]
    [InlineData("they, them, theirs", "Ask her about it.", true)]
    [InlineData("it", "It did it itself.", false)]
    [InlineData("one", "The oneself thing again.", false)]
    [InlineData("él, ella", "Pregúntale a ÉL.", false)]
    [InlineData("él, ella", "Pregúntale a Élan.", true)]
    public void TheAgentsPronounsAndTheirReflexivesAreTheThirdPerson(string pronouns, string text, bool expected)
    {
        var scene = Scene(text, pronouns: pronouns.Split(", "));
        Assert.Equal(expected, ChannelAudienceAdmission.Admits(scene, 0.999, true, 0.95));
        Assert.True(ChannelAudienceAdmission.Admits(scene with { ChannelMode = "text" }, 0.999, true, 0.95));
    }

    [Fact]
    public void ThirdPersonWordsAddEachPronounsReflexiveOnce()
    {
        Assert.Equal(["she", "her", "herself", "hers", "they", "them", "themselves", "themself"],
            AgentPronouns.ThirdPersonWords(["She", "HER", "hers", "they", "them"]));
        Assert.Equal(["her", "herself", "him", "himself"], AgentPronouns.ThirdPersonWords(["her", "herself", "him"]));
    }

    [Fact]
    public void AVoiceLineThatEndedWhileHerReplyPlayedIsNotForHer()
    {
        Assert.False(ChannelAudienceAdmission.Admits(Scene("Yeah.", Reply(0)), 0.999, true, 0.95));
        Assert.False(ChannelAudienceAdmission.Admits(Scene("Yeah.", Reply(-3)), 0.999, true, 0.95));
        Assert.True(ChannelAudienceAdmission.Admits(Scene("Yeah.", Reply(1)), 0.999, true, 0.95));
        // Text has no playback.
        Assert.True(ChannelAudienceAdmission.Admits(Scene("Yeah.", Reply(0), mode: "text"), 0.999, true, 0.95));
    }

    [Fact]
    public void AnAnswerToHerQuestionPassesWithoutTheThreshold()
    {
        Assert.True(ChannelAudienceAdmission.Admits(Scene("Yes.", Reply(5, asked: true)), 0.1, false, 0.95));
        Assert.True(ChannelAudienceAdmission.Admits(Scene("Yes.", Reply(10, asked: true)), 0.1, false, 0.95));
        Assert.False(ChannelAudienceAdmission.Admits(Scene("Yes.", Reply(10.5, asked: true)), 0.1, false, 0.95));
        Assert.False(ChannelAudienceAdmission.Admits(Scene("Yes.", Reply(5)), 0.1, false, 0.95));
        Assert.False(ChannelAudienceAdmission.Admits(Scene("Yes.", Reply(5, to: "sam", asked: true)), 0.1, false, 0.95));
        Assert.False(ChannelAudienceAdmission.Admits(Scene("Yes.", Reply(5, asked: true), [new(At.AddSeconds(-8), "sam", "what")]), 0.1, false, 0.95));
        // The speaker's own lines since, and anyone's before her reply began, do not count.
        Assert.True(ChannelAudienceAdmission.Admits(Scene("Yes.", Reply(5, asked: true),
            [new(At.AddSeconds(-8), "me", "uh"), new(At.AddSeconds(-40), "sam", "earlier")]), 0.1, false, 0.95));
        Assert.False(ChannelAudienceAdmission.Admits(Scene("Yes.", Reply(5, asked: true), mode: "text"), 0.1, false, 0.95));
        Assert.False(ChannelAudienceAdmission.Admits(Scene("She asked me.", Reply(5, asked: true)), 0.1, false, 0.95));
    }

    [Theory]
    [InlineData("What now?", true)]
    [InlineData("What now?\"*", true)]
    [InlineData("What now?**  ", true)]
    [InlineData("Is it. Done.", false)]
    [InlineData("? and done", false)]
    public void AReplyAsksWhenItEndsWithAQuestionMark(string text, bool expected) =>
        Assert.Equal(expected, ShadowReply.AsksQuestion(text));
}
