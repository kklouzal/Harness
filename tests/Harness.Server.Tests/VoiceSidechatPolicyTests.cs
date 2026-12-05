using Microsoft.AspNetCore.Http;
using Xunit;

namespace Harness.Server.Tests;

public sealed class VoiceSidechatPolicyTests
{
    private static readonly DateTime At = new(2026, 12, 5, 18, 0, 0, DateTimeKind.Utc);

    private static ShadowScene Reference(string text = "Could you check that?", ShadowReply? reply = null,
        IReadOnlyList<ShadowLine>? earlier = null, bool crowded = false) =>
        new("voice", "Claudia", "speaker", text, At, [], earlier ?? [], reply,
            Crowd: new(null, 0, crowded), AgentGender: AgentGender.Female);

    private static VoiceSidechatPlayback Playback(int ageMilliseconds = 1_000, string? target = "speaker") =>
        new(target, At.AddMilliseconds(-ageMilliseconds));

    private static ShadowLine Other() => new(At.AddSeconds(-1), "other", "Speaking to another person.");

    [Theory]
    [InlineData(-1, false, false)]
    [InlineData(1, true, true)]
    [InlineData(10_000, true, true)]
    [InlineData(10_001, true, false)]
    [InlineData(10_001, false, true)]
    [InlineData(60_000, false, true)]
    [InlineData(60_001, false, false)]
    public void ContinuationUsesInclusiveGroupAndSoloLimits(int milliseconds, bool group, bool inContinuation)
    {
        var playback = Playback(milliseconds);
        var history = group ? new[] { Other() } : Array.Empty<ShadowLine>();
        Assert.Equal(inContinuation, VoiceSidechatPolicy.InContinuation(Reference(), history, playback));
    }

    [Fact]
    public void SoloClassificationUsesTheLastEightTotalTurns()
    {
        var history = new[] { Other() with { At = At.AddSeconds(-75) } }.Concat(
            Enumerable.Range(0, 8).Select(index =>
                new ShadowLine(At.AddSeconds(index - 30), index % 2 == 0 ? "speaker" : null, "Continuation."))).ToArray();

        Assert.True(VoiceSidechatPolicy.InContinuation(Reference(), history, Playback(30_000)));
        Assert.False(VoiceSidechatPolicy.InContinuation(Reference(), history.SkipLast(1).ToArray(), Playback(30_000)));
    }

    [Theory]
    [InlineData("other")]
    [InlineData(null)]
    public void RequiresCompletedPlaybackAddressedToTheCurrentSpeaker(string? target)
    {
        Assert.False(VoiceSidechatPolicy.InContinuation(Reference(), [], Playback(target: target)));
        Assert.False(VoiceSidechatPolicy.InContinuation(Reference(), [], null));
    }

    [Fact]
    public void TheQuestionShortcutIsIndependentOfModelHistory()
    {
        var question = new ShadowReply("speaker", At.AddSeconds(-1), At.AddSeconds(-5), AskedQuestion: true);
        Assert.Equal(VoiceSidechatDecision.Score, VoiceSidechatPolicy.ReferenceDecision(Reference()));
        Assert.Equal(VoiceSidechatDecision.Respond, VoiceSidechatPolicy.ReferenceDecision(Reference(reply: question)));
        var intervening = new[] { Other() };
        Assert.Equal(VoiceSidechatDecision.Score, VoiceSidechatPolicy.ReferenceDecision(Reference(reply: question, earlier: intervening)));
    }

    [Fact]
    public void ExistingCrowdThirdPersonAndPlayingGuardsStillApplyBeforeEitherAdmissionPath()
    {
        var question = new ShadowReply("speaker", At.AddSeconds(-1), At.AddSeconds(-5), AskedQuestion: true);
        var playing = question with { EndedAt = At };
        Assert.Equal(VoiceSidechatDecision.Listen,
            VoiceSidechatPolicy.ReferenceDecision(Reference(reply: question, crowded: true)));
        Assert.Equal(VoiceSidechatDecision.Listen,
            VoiceSidechatPolicy.ReferenceDecision(Reference("She is speaking to him.", question)));
        Assert.Equal(VoiceSidechatDecision.Listen,
            VoiceSidechatPolicy.ReferenceDecision(Reference(reply: playing)));
    }

    [Theory]
    [InlineData("presence", 2, 0, true)]
    [InlineData("presence", 0, 0, true)]
    [InlineData("presence", null, 0, false)]
    [InlineData("presence", 2, 1, false)]
    [InlineData("recent_speakers", null, 0, false)]
    [InlineData("activity", null, 0, false)]
    public void FirstContactRequiresKnownPresenceAndNoOtherRecentSpeakers(string rosterSource, int? present,
        int others, bool eligible)
    {
        var scene = Reference(string.Join(' ', Enumerable.Repeat("word", 24))) with
        {
            RosterSource = rosterSource,
            Crowd = new(present, others, false),
        };

        Assert.Equal(eligible, VoiceSidechatPolicy.IsFirstContactCandidate(scene));
    }

    [Theory]
    [InlineData(23, "\u2003", false)]
    [InlineData(24, "\u2003", true)]
    [InlineData(24, "\u00A0", true)]
    [InlineData(24, "\u001C", true)]
    [InlineData(24, "\u200B", false)]
    public void FirstContactWordCutoffUsesPythonWhitespace(int words, string separator, bool eligible)
    {
        var text = "\t " + string.Join(separator + separator, Enumerable.Repeat("word", words)) + " \n";
        var scene = Reference(text) with { RosterSource = AudienceRosterSource.Presence, Crowd = new(0, 0, false) };

        Assert.Equal(eligible, VoiceSidechatPolicy.IsFirstContactCandidate(scene));
    }
}

public sealed class VoiceSidechatClientConfigurationTests
{
    [Theory]
    [InlineData("http://127.0.0.1:9970/")]
    [InlineData("http://[::1]:9970/")]
    [InlineData("https://192.168.1.50:9970/")]
    public void AcceptsSupportedOriginsWithoutOpeningAConnection(string origin)
    {
        using var client = new VoiceSidechatClient(new Uri(origin), "test-key");
    }

    [Theory]
    [InlineData("http://192.168.1.50:9970/")]
    [InlineData("https://8.8.8.8/")]
    [InlineData("https://localhost/")]
    [InlineData("https://user@192.168.1.50/")]
    [InlineData("https://192.168.1.50/path")]
    [InlineData("https://192.168.1.50/?query")]
    [InlineData("https://192.168.1.50/#fragment")]
    public void RejectsOriginsOutsideTheTransportContract(string origin) =>
        Assert.Throws<ArgumentException>("endpoint", () => new VoiceSidechatClient(new Uri(origin), "test-key"));

    [Fact]
    public async Task FirstContactRejectsTheContinuationModelsRevision()
    {
        await using var server = await LoopbackHttpServer.StartAsync(context => context.Response.WriteAsJsonAsync(new
        {
            score = 0.9,
            model_revision = VoiceSidechatClient.ModelRevision,
        }, context.RequestAborted));
        using var client = new VoiceSidechatClient(server.BaseAddress, "test-key");
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.ScoreAsync(new("Claudia", "h1", "Could you check that?", [], false), firstContact: true, bounded.Token));
    }
}
