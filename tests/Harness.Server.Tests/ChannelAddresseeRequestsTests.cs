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

    private static ShadowScene Voice(IReadOnlyList<ShadowHuman> humans, IReadOnlyList<ShadowLine>? earlier = null) =>
        new("voice", "Nova", "me", "hello", At, humans, earlier ?? [], null, AudienceRosterSource.Presence);

    [Fact]
    public void VoiceRanksByBlendedRecentAndWeeklyActivityWithSilentParticipantsLast()
    {
        // Blend 0.7 · recent / max + 0.3 · week / max: Rae (recent 1, week 10) 0.7 + 0.03; Wes (week 100, not recent) 0.3; Ann
        // (recent 0.3, week 10) 0.21 + 0.03; a silent participant 0, ties then by label and id.
        var humans = new ShadowHuman[]
        {
            new("me", "Me", 5, 500), new("zed", "Zed", 0, 0), new("ann", "Ann", 0.3, 10), new("wes", "Wes", 0, 100),
            new("rae", "Rae", 1, 10), new("abe", "Abe", 0, 0),
        };
        Assert.Equal(["Rae", "Wes", "Ann", "Abe", "Zed"], ChannelAddresseeRequests.Others(Voice(humans)).Select(human => human.Label));
        // Order-independent and deterministic.
        Assert.Equal(ChannelAddresseeRequests.Others(Voice(humans)), ChannelAddresseeRequests.Others(Voice([.. humans.Reverse()])));
        // Nobody active at all: by label, then native id.
        Assert.Equal(["Abe", "Abe", "Zed"], ChannelAddresseeRequests.Others(Voice(
            [new("z", "Zed", 0, 0), new("b", "Abe", 0, 0), new("a", "Abe", 0, 0)])).Select(human => human.Label));
        Assert.Equal(["a", "b"], ChannelAddresseeRequests.Others(Voice([new("b", "Abe", 0, 0), new("a", "Abe", 0, 0)])).Select(human => human.NativeUserId));
    }

    [Fact]
    public void AVoiceSpeakerOfTheLastThreeMinutesAlwaysGetsACardEvictingTheLowestBlendedScore()
    {
        // Eight regulars with large weekly activity fill the seven slots by blend; Kit spoke once 170 s ago (tiny recent
        // activity, small week), so the blend alone would leave Kit out. Kit is reserved: the lowest-scored regular goes.
        var humans = new List<ShadowHuman>();
        for (var index = 0; index < 8; index++)
            humans.Add(new($"r{index}", $"Regular {index}", 0.5 - index * 0.01, 1000 - index, At.AddMinutes(-10 - index)));
        humans.Add(new("kit", "Kit", Math.Exp(-170 / 300.0) * 0.01, 1, At.AddSeconds(-170)));
        var others = ChannelAddresseeRequests.Others(Voice(humans));
        Assert.Equal(7, others.Count);
        Assert.Contains(others, human => human.NativeUserId == "kit");
        Assert.Equal(["r0", "r1", "r2", "r3", "r4", "r5"], others.Where(human => human.NativeUserId != "kit").Select(human => human.NativeUserId));
        // Listed in blended order, the reserved included (last here).
        Assert.Equal("kit", others[^1].NativeUserId);
        // At 181 s Kit is no longer reserved and the blend decides.
        humans[^1] = humans[^1] with { LastSpokeAt = At.AddSeconds(-181) };
        Assert.DoesNotContain(ChannelAddresseeRequests.Others(Voice(humans)), human => human.NativeUserId == "kit");
        // Someone the agent answered within the history window keeps a card, so its reply's "to" can name them.
        var earlier = new List<ShadowLine> { new(At.AddSeconds(-30), null, "Sure thing.", "kit") };
        var request = ChannelAddresseeRequests.Build(Voice(humans, earlier));
        Assert.Contains(request.Present, card => card.Label == "Kit");
        Assert.Equal([ChannelAddresseeRequests.PersonId("kit")], request.History.Single().To);
        // More recent speakers than slots: the most recent seven.
        var crowd = Enumerable.Range(0, 9).Select(index => new ShadowHuman($"c{index}", $"C {index}", 0.1, 1, At.AddSeconds(-10 * (index + 1)))).ToList();
        Assert.Equal(Enumerable.Range(0, 7).Select(index => $"c{index}").Order(StringComparer.Ordinal),
            ChannelAddresseeRequests.Others(Voice(crowd)).Select(human => human.NativeUserId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EqualLabelsAreToldApartByUsernameThenByNumber()
    {
        var humans = new ShadowHuman[]
        {
            new("s2", "Sam", 0.5, 10, null, "sam_two"), new("s1", "Sam", 0.4, 10, null, "sam_one"), new("n1", "nova", 0.3, 10),
            new("n2", "Nova", 0.2, 10), new("k1", "Kim", 0.1, 10, null, "Kim"), new("k2", "kim", 0.05, 10), new("x", "Xu", 0, 0),
        };
        var request = ChannelAddresseeRequests.Build(new("text", "Nova", "me", "hello", At, humans, [], null));
        Assert.Equal(["Nova", "Sam (sam_two)", "Sam (sam_one)", "nova (2)", "Nova (3)", "Kim", "kim (2)", "Xu"],
            request.Present.Select(card => card.Label));
        // The suffix stays whole within forty code points.
        var label = ChannelAddresseeRequests.DistinctLabels("Nova", [new("a", new string('a', 40), 0, 0), new("b", new string('a', 40), 0, 0)]);
        Assert.Equal([new string('a', 40), new string('a', 36) + " (2)"], label);
    }
}
