using System.Text.Json;
using Xunit;

namespace Harness.Server.Tests;

public sealed class CloakVoiceContextProtocolTests
{
    private static Dictionary<string, object?> Envelope() => new()
    {
        ["eventKey"] = "voice:one",
        ["messageId"] = "voice:one",
        ["scopeId"] = "scope",
        ["conversationId"] = "room",
        ["userId"] = "speaker",
        ["audioPath"] = "/not-used.wav",
        ["mediaType"] = "audio/wav",
        ["sessionId"] = Guid.NewGuid(),
        ["timingSource"] = "receiver",
        ["startedAt"] = "2026-10-24T12:00:00Z",
        ["endedAt"] = "2026-10-24T12:00:02Z",
        ["occurredAt"] = "2026-10-24T12:00:02Z"
    };

    [Fact]
    public void NativeReceiverTimingAndSessionArePreserved()
    {
        var input = Envelope();
        var parsed = CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input));
        Assert.Equal((Guid)input["sessionId"]!, parsed.SessionId);
        Assert.Equal(new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc), parsed.StartedAt);
        Assert.Equal(parsed.OccurredAt, parsed.EndedAt);
    }

    [Theory]
    [InlineData("sessionId", "bad")]
    [InlineData("sessionId", "00000000-0000-0000-0000-000000000000")]
    [InlineData("startedAt", "2026-10-24T12:00:03Z")]
    [InlineData("startedAt", "2026-10-24T12:00:00")]
    [InlineData("endedAt", "2026-10-24T12:00:01Z")]
    [InlineData("timingSource", "source")]
    public void InvalidSessionOrTimingIsRejected(string field, string value)
    {
        var input = Envelope();
        input[field] = value;
        Assert.Throws<ChannelProtocolException>(() => CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)));
    }

    [Theory]
    [InlineData("startedAt")]
    [InlineData("endedAt")]
    [InlineData("timingSource")]
    public void SessionMetadataRequiresCompleteReceiverTiming(string field)
    {
        var input = Envelope();
        input.Remove(field);
        Assert.Throws<ChannelProtocolException>(() => CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)));
    }
}
