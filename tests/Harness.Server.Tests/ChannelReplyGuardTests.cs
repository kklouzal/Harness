using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelReplyGuardTests
{
    private static readonly DateTime At = new(2026, 11, 15, 18, 0, 0, DateTimeKind.Utc);

    private static ShadowScene Scene(string text, ShadowReply? reply = null, IReadOnlyList<ShadowLine>? earlier = null, bool crowded = false,
        string mode = "voice", string? gender = AgentGender.Female) =>
        new(mode, "Claudia", "me", text, At, earlier ?? [], reply, Crowd: new(null, 0, crowded), AgentGender: gender);

    private static ShadowReply Reply(double endedSecondsAgo, string to = "me", bool asked = false, double startedSecondsAgo = 30) =>
        new(to, At.AddSeconds(-endedSecondsAgo), At.AddSeconds(-startedSecondsAgo), asked);

    private static bool CanScore(ShadowScene scene) => VoiceSidechatPolicy.ReferenceDecision(scene) != VoiceSidechatDecision.Listen;

    private static bool UsesQuestionShortcut(ShadowScene scene) => VoiceSidechatPolicy.ReferenceDecision(scene) == VoiceSidechatDecision.Respond;

    [Fact]
    public void ACrowdedRoomNeverAdmits() =>
        Assert.False(CanScore(Scene("Could you dim the lamp?", crowded: true)));

    [Theory]
    [InlineData("I said she didn't understand.", false)]
    [InlineData("Ask her about it.", false)]
    [InlineData("She's right, you know.", true)]
    [InlineData("Shell out for it.", true)]
    public void ALineAboutHerWithoutAYouIsNotForHer(string text, bool expected)
    {
        Assert.Equal(expected, CanScore(Scene(text)));
        // Measured in voice only: text keeps the threshold alone.
        Assert.True(CanScore(Scene(text, mode: "text")));
    }

    [Theory]
    [InlineData("I said she didn't understand.")]
    [InlineData("Ask her about it.")]
    [InlineData("She did it herself.")]
    [InlineData("Ask him about it.")]
    public void AnAgentWithoutAGenderHasNoThirdPersonCheck(string text) =>
        Assert.True(CanScore(Scene(text, gender: null)));

    [Theory]
    [InlineData("Ask him about it.", false)]
    [InlineData("He did it himself.", false)]
    [InlineData("That one is HIS.", false)]
    [InlineData("He's right, you know.", true)]
    [InlineData("Ask her about it.", true)]
    [InlineData("The hero's journey, whichever.", true)]
    public void AMaleAgentsThirdPersonIsHeHimHisHimself(string text, bool expected)
    {
        var scene = Scene(text, gender: AgentGender.Male);
        Assert.Equal(expected, CanScore(scene));
        Assert.True(CanScore(scene with { ChannelMode = "text" }));
    }

    [Fact]
    public void ThirdPersonWordsAreTheRoundThirtyFiveWordsForFemale()
    {
        Assert.Equal(["she", "her", "hers", "herself"], AgentGender.ThirdPersonWords(AgentGender.Female));
        Assert.Equal(["he", "him", "his", "himself"], AgentGender.ThirdPersonWords(AgentGender.Male));
        Assert.Empty(AgentGender.ThirdPersonWords(null));
    }

    [Fact]
    public void AVoiceLineThatEndedWhileHerReplyPlayedIsNotForHer()
    {
        Assert.False(CanScore(Scene("Yeah.", Reply(0))));
        Assert.False(CanScore(Scene("Yeah.", Reply(-3))));
        Assert.True(CanScore(Scene("Yeah.", Reply(1))));
        // Text has no playback.
        Assert.True(CanScore(Scene("Yeah.", Reply(0), mode: "text")));
    }

    [Fact]
    public void AnAnswerToHerQuestionPassesWithoutTheThreshold()
    {
        Assert.True(UsesQuestionShortcut(Scene("Yes.", Reply(5, asked: true))));
        Assert.True(UsesQuestionShortcut(Scene("Yes.", Reply(10, asked: true))));
        Assert.False(UsesQuestionShortcut(Scene("Yes.", Reply(10.5, asked: true))));
        Assert.False(UsesQuestionShortcut(Scene("Yes.", Reply(5))));
        Assert.False(UsesQuestionShortcut(Scene("Yes.", Reply(5, to: "sam", asked: true))));
        Assert.False(UsesQuestionShortcut(Scene("Yes.", Reply(5, asked: true), [new(At.AddSeconds(-8), "sam", "what")])));
        // The speaker's own lines since, and anyone's before her reply began, do not count.
        Assert.True(UsesQuestionShortcut(Scene("Yes.", Reply(5, asked: true),
            [new(At.AddSeconds(-8), "me", "uh"), new(At.AddSeconds(-40), "sam", "earlier")])));
        Assert.False(UsesQuestionShortcut(Scene("Yes.", Reply(5, asked: true), mode: "text")));
        Assert.False(UsesQuestionShortcut(Scene("She asked me.", Reply(5, asked: true))));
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
