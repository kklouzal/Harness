using System.Text.Json;
using Microsoft.Extensions.Configuration;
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

    [Fact]
    public void OnlyAnExactDeliveryAndFencedCaptureCanAttestThatPlaybackHadNotStarted()
    {
        var input = Envelope();
        Assert.Null(CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)).UnstartedDeliveryId);
        var delivery = Guid.NewGuid();
        input["unstartedDeliveryId"] = delivery;
        Assert.Equal(delivery, CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)).UnstartedDeliveryId);
        input["unstartedDeliveryId"] = Guid.Empty;
        Assert.Throws<ChannelProtocolException>(() => CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)));
        input["unstartedDeliveryId"] = delivery;
        input.Remove("sessionId");
        Assert.Throws<ChannelProtocolException>(() => CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)));
    }

    [Fact]
    public void TheModelRecordIsKeptOnlyWhenItIsABoundedObject()
    {
        var input = Envelope();
        Assert.Null(CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)).Turn);
        input["turn"] = new { end = "smart_turn", scores = new[] { new[] { 300, 0.9 } } };
        var kept = CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)).Turn;
        Assert.Equal("smart_turn", kept!.Value.GetProperty("end").GetString());
        // Diagnostics never fail an utterance: a bad record is left out, the speech stands.
        input["turn"] = "not an object";
        Assert.Null(CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)).Turn);
        input["turn"] = new { padding = new string('x', 4_000) };
        Assert.Null(CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)).Turn);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData("false", null)]
    [InlineData(null, null)]
    public void VoiceOverlapDistinguishesObservedQuietFromMissingEvidence(object? value, bool? expected)
    {
        var input = Envelope();
        if (value is not null) input["turn"] = new { othersSpeaking = value };
        Assert.Equal(expected, CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)).OthersSpeaking);
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("10000", 10_000)]
    [InlineData("60000", 60_000)]
    [InlineData("60001", null)]
    [InlineData("-1", null)]
    [InlineData("\"10000\"", null)]
    [InlineData("10.5", null)]
    [InlineData(null, null)]
    public void DetectedSpeechLengthReadsOnlyBoundedIntegralSpeechMs(string? value, int? expected)
    {
        var input = Envelope();
        var turn = new Dictionary<string, object?> { ["vadSpeechMs"] = 456, ["silenceMs"] = 789 };
        if (value is not null)
        {
            using var duration = JsonDocument.Parse(value);
            turn["speechMs"] = duration.RootElement.Clone();
        }
        input["turn"] = turn;
        Assert.Equal(expected, CloakVoiceUtterance.Parse(JsonSerializer.SerializeToElement(input)).SpeechMilliseconds);
    }

    [Theory]
    [InlineData("live")]
    [InlineData("shadow")]
    [InlineData("off")]
    public void VoiceTurnDetectionAcceptsItsModes(string mode) =>
        Assert.Equal(mode, new CloakAdapterSettings(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Channels:Cloak:VoiceTurnDetection"] = mode }).Build()).VoiceTurnDetection);

    [Fact]
    public void VoiceTurnDetectionDefaultsToLiveAndRejectsAnythingElse()
    {
        Assert.Equal("live", new CloakAdapterSettings(new ConfigurationBuilder().Build()).VoiceTurnDetection);
        Assert.Throws<InvalidOperationException>(() => new CloakAdapterSettings(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Channels:Cloak:VoiceTurnDetection"] = "sometimes" }).Build()));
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
