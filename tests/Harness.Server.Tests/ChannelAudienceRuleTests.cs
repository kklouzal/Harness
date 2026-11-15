using Xunit;

namespace Harness.Server.Tests;

/// <summary>
/// The Audience threshold's rule (ChannelAudienceAdmission.Admits, docs/channels.md "Audience threshold"), round 35
/// (review/feature-audit-20261111/audience-r35.md).
/// </summary>
public sealed class ChannelAudienceRuleTests
{
    private static readonly DateTime At = new(2026, 11, 15, 18, 0, 0, DateTimeKind.Utc);

    private static ShadowScene Scene(string text, ShadowReply? reply = null, IReadOnlyList<ShadowLine>? earlier = null, bool crowded = false,
        string mode = "voice") =>
        new(mode, "Claudia", "me", text, At, [], earlier ?? [], reply, Crowd: new(null, 0, crowded));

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
