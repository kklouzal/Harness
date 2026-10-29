using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelVoiceActivityParsingTests
{
    private static readonly ChannelAccountContext Account = new(Guid.NewGuid(), Guid.NewGuid(), CloakChannelAdapter.Type,
        JsonSerializer.SerializeToElement(new { }));

    [Fact]
    public void PlaybackTimingIsReadFromAVoiceResultAndMalformedTimingIsDropped()
    {
        var timing = CloakBridgeProcess.ReadPlaybackTiming(JsonSerializer.SerializeToElement(new
        {
            playback = new { startedAt = "2026-10-29T03:00:01.250Z", endedAt = "2026-10-29T03:00:05Z", waitedMs = 900, waitOutcome = "waited" }
        }));
        Assert.Equal(new VoicePlaybackTiming(new DateTime(2026, 10, 29, 3, 0, 1, 250, DateTimeKind.Utc),
            new DateTime(2026, 10, 29, 3, 0, 5, DateTimeKind.Utc), 900, "waited"), timing);
        Assert.Null(CloakBridgeProcess.ReadPlaybackTiming(JsonSerializer.SerializeToElement(new { })));
        Assert.Null(CloakBridgeProcess.ReadPlaybackTiming(JsonSerializer.SerializeToElement(new { playback = new { startedAt = "later" } })));
        var odd = CloakBridgeProcess.ReadPlaybackTiming(JsonSerializer.SerializeToElement(new
        {
            playback = new { startedAt = "2026-10-29T03:00:01Z", waitedMs = -5, waitOutcome = "forever" }
        }));
        Assert.Equal((null, 0, "none"), (odd!.EndedAt, odd.WaitedMs, odd.WaitOutcome));
    }

    [Fact]
    public void BridgeVoiceEventsBecomeActivityRowsAndUnknownOnesAreDropped()
    {
        var repair = CloakRuntimeHost.ReadVoiceEvent(Account, JsonSerializer.SerializeToElement(new
        {
            type = "voice_event",
            kind = "receive_repair",
            scopeId = "server",
            conversationId = "channel",
            occurredAt = "2026-10-29T03:00:00Z",
            userId = "tater",
            reason = "no-frames"
        }))!;
        Assert.Equal(("receive_repair", "server", "channel", "tater", new DateTime(2026, 10, 29, 3, 0, 0, DateTimeKind.Utc)),
            (repair.Kind, repair.ScopeId, repair.ConversationId, repair.NativeUserId, repair.OccurredAt));
        Assert.Equal("""{"reason":"no-frames"}""", JsonSerializer.Serialize(repair.Detail));
        var attached = CloakRuntimeHost.ReadVoiceEvent(Account, JsonSerializer.SerializeToElement(new
        {
            kind = "bot_attached",
            scopeId = "server",
            conversationId = "channel",
            participants = 4
        }))!;
        Assert.Equal("""{"participants":4}""", JsonSerializer.Serialize(attached.Detail));
        Assert.Null(CloakRuntimeHost.ReadVoiceEvent(Account, JsonSerializer.SerializeToElement(new { kind = "utterance" })));
        Assert.Null(CloakRuntimeHost.ReadVoiceEvent(Account, JsonSerializer.SerializeToElement(new { kind = 7 })));
    }
}
