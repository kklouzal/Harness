using Xunit;

namespace Harness.Server.Tests;

/// <summary>Shadow scoring's request construction and decisions (docs/channels.md "Shadow scoring").</summary>
public sealed class ChannelAddresseeRequestsTests
{
    private static readonly DateTime At = new(2026, 11, 14, 20, 0, 0, DateTimeKind.Utc);

    private static ShadowScene Scene(string text, IReadOnlyList<ShadowHuman>? humans = null, IReadOnlyList<ShadowLine>? earlier = null,
        ShadowReply? reply = null, string mode = "voice") =>
        new(mode, "Nova", "me", text, At, humans ?? [new("me", "Me", 3, 50), new("sam", "Sam", 1, 10)], earlier ?? [], reply);

    [Fact]
    public void TheAgentComesFirstThenAtMostSevenOthersByRecentThenWeeklyActivity()
    {
        var humans = new List<ShadowHuman> { new("me", "Me", 9, 99) };
        for (var index = 0; index < 10; index++) humans.Add(new($"u{index}", $"User {index}", index < 3 ? 0.5 * index : 0, 100 - index));
        var request = ChannelAddresseeRequests.Build(Scene("hello", humans));
        Assert.Equal(8, request.Present.Count);
        Assert.Equal(("agent", "Nova"), (request.Present[0].Id, request.Present[0].Label));
        Assert.Equal(ChannelAddresseeRequests.VoiceAgentFeatures, request.Present[0].Features);
        // Recent activity first (u2, u1), then the week's (u0, u3, u4...), never the speaker.
        Assert.Equal(["User 2", "User 1", "User 0", "User 3", "User 4", "User 5", "User 6"], request.Present.Skip(1).Select(card => card.Label));
        Assert.All(request.Present.Skip(1), card => Assert.Empty(card.Aliases));
        Assert.Equal(ChannelAddresseeRequests.PersonId("u2"), request.Present[1].Id);
        Assert.Equal(ChannelAddresseeRequests.TextAgentFeatures, ChannelAddresseeRequests.Build(Scene("hi", mode: "text")).Present[0].Features);
    }

    [Fact]
    public void HistoryHoldsTheLastFourLinesOfTheWindowWithWhoTheyWereTo()
    {
        var earlier = new List<ShadowLine>
        {
            new(At.AddSeconds(-200), "sam", "too old for voice"),
            new(At.AddSeconds(-100), "stranger", "not among the people"),
            new(At.AddSeconds(-90), "sam", "Nova, what's up?"),
            new(At.AddSeconds(-80), null, "All good.", "sam"),
            new(At.AddSeconds(-50), "me", "tell Nova hi"),
            new(At.AddSeconds(-40), null, "Hello  there,\n me!", "me"),
            new(At.AddSeconds(-30), "sam", "lol"),
            new(At.AddSeconds(5), "sam", "after the line"),
        };
        var request = ChannelAddresseeRequests.Build(Scene("  thanks   Nova ", earlier: earlier));
        Assert.Equal("thanks Nova", request.Text);
        var sam = ChannelAddresseeRequests.PersonId("sam");
        Assert.Equal(
            [("agent", sam, "All good."), ("player", "", "tell Nova hi"), ("agent", "player", "Hello there, me!"), (sam, "", "lol")],
            request.History.Select(line => (line.Speaker, string.Join(",", line.To), line.Text)));
        // Voice keeps 120 seconds of history, text ten minutes.
        ShadowLine[] old = [new(At.AddSeconds(-200), "sam", "older")];
        Assert.Empty(ChannelAddresseeRequests.Build(Scene("x", earlier: old)).History);
        Assert.Single(ChannelAddresseeRequests.Build(Scene("x", earlier: old, mode: "text")).History);
    }

    [Fact]
    public void AHumanLineThatCallsTheAgentIsToTheAgent()
    {
        var request = ChannelAddresseeRequests.Build(Scene("ok", earlier: [new(At.AddSeconds(-5), "sam", "Nova, play jazz")]));
        Assert.Equal(["agent"], request.History.Single().To);
    }

    [Theory]
    // Name present: called, or the model sure enough.
    [InlineData("Nova, play jazz", 0.1, 0.0, 0.0, null, 0, "respond", "call", "respond")]
    [InlineData("Nova did it", 0.95, 0.0, 0.0, null, 0, "respond", "call", "respond")]
    [InlineData("tell Nova hi", 0.95, 0.0, 0.0, null, 0, "respond", "score", "respond")]
    [InlineData("tell Nova hi", 0.5, 0.0, 0.0, null, 0, "ignore", "none", "respond")]
    // No name: only a sure follow-up to the agent's reply to this speaker that ended at most 20 s before.
    [InlineData("louder", 0.9995, 0.1, 0.1, "me", 20, "respond", "follow_up", "ignore")]
    [InlineData("louder", 0.9995, 0.1, 0.1, "me", 21, "ignore", "none", "ignore")]
    [InlineData("louder", 0.9995, 0.1, 0.1, "sam", 5, "ignore", "none", "ignore")]
    [InlineData("louder", 0.998, 0.1, 0.1, "me", 5, "ignore", "none", "ignore")]
    [InlineData("louder", 0.9995, 0.6, 0.1, "me", 5, "ignore", "none", "ignore")]
    [InlineData("louder", 0.9995, 0.1, 0.6, "me", 5, "ignore", "none", "ignore")]
    public void ShadowDecisionsFollowTheEvaluatedRule(string text, double agent, double unclear, double group, string? replyTo,
        int secondsSinceReply, string shadow, string reason, string legacy)
    {
        var scene = Scene(text, reply: replyTo is null ? null : new(replyTo, At.AddSeconds(-secondsSinceReply)));
        var decisions = ChannelAddresseeRequests.Decide(scene, new(false, "none"), new([agent, 0.0], unclear, group));
        Assert.Equal((shadow, reason, legacy, "ignore", "none"),
            (decisions.Shadow, decisions.ShadowReason, decisions.Legacy, decisions.Live, decisions.LiveReason));
        Assert.Null(ChannelAddresseeRequests.Decide(scene, new(true, "always"), null).Shadow);
        // What Harness answers for a reason other than the name passes under the shadow rule too, as under legacy.
        foreach (var passed in new[] { "native", "always" })
        {
            var other = ChannelAddresseeRequests.Decide(scene, new(true, passed), new([agent, 0.0], unclear, group));
            Assert.Equal(("respond", shadow == "respond" ? reason : passed), (other.Shadow, other.ShadowReason));
        }
        Assert.Equal("respond", ChannelAddresseeRequests.Decide(scene, new(true, "always"), null).Legacy);
    }

    [Fact]
    public void LabelsAreSanitizedAndCutToFortyCodePoints()
    {
        Assert.Equal(new string('a', 39) + "\U0001F600", ChannelAddresseeRequests.Label(new string('a', 39) + "\U0001F600" + "bbb"));
        Assert.Equal("Sam Ortiz", ChannelAddresseeRequests.Label("  Sam\n Ortiz "));
        Assert.Equal(ChannelSenderLabel.UnknownSender, ChannelAddresseeRequests.Label("  "));
    }
}
