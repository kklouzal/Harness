using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelVoiceContextTests
{
    private static readonly DateTime Epoch = new(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ChannelVoiceTarget Room = new("scope", "room");
    private static readonly ChannelVoiceContextRoute Route = new(Guid.Parse("6f1c3a52-6d0e-4c1a-9b39-2f4a7d3e1b01"), 1);
    private static ChannelAccountContext Account() => new(Guid.NewGuid(), Guid.NewGuid(), "cloak", JsonSerializer.SerializeToElement(new { }));
    private static ChannelVoiceParticipant Speaker(string id) => new(id, false, false, false, false, false);
    private static ChannelVoiceSession Session(params string[] ids) => new("connected", Room.ScopeId, Room.ConversationId,
        Epoch, ids.Select(Speaker).ToArray(), true, "duplexReady", true, true);
    private static IConfiguration Settings(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(p =>
            new KeyValuePair<string, string?>("Channels:VoiceContext:" + p.Key, p.Value))).Build();
    private static CloakVoiceUtterance Utterance(Guid session, string user, string key, int second = 0) =>
        new(key, key, Room.ScopeId, Room.ConversationId, user, user + " label", "/not-used.wav", "audio/wav",
            Epoch.AddSeconds(second + 1), session, Epoch.AddSeconds(second), Epoch.AddSeconds(second + 1));

    [Fact]
    public void AllSpeakersShareOneChronologyAndPerUserProjections()
    {
        var clock = new ManualClock(Epoch.AddMinutes(1));
        using var store = new ChannelVoiceContextStore(Settings(), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice", "bob"));
        var first = Utterance(session, "alice", "first", 5);
        var second = Utterance(session, "bob", "second", 1);
        var tied = Utterance(session, "alice", "tied", 5);
        Assert.True(store.TryCapture(account, first, out var one));
        Assert.True(store.TryCapture(account, second, out var two));
        Assert.True(store.TryCapture(account, tied, out var three));
        Assert.True(store.Append(account, three!, tied, "Tie", Route));
        Assert.True(store.Append(account, two!, second, "Other speaker", Route));
        Assert.True(store.Append(account, one!, first, "First", Route));
        Assert.False(store.Append(account, one!, first, "Duplicate", Route));
        var snapshot = Assert.IsType<ChannelVoiceContextSnapshot>(store.Read(account, Room, Route));
        Assert.Equal(new[] { "second", "first", "tied" }, snapshot.Transcripts.Select(t => t.EventKey));
        Assert.Equal(new[] { "first", "tied" }, snapshot.Participants.Single(p => p.NativeUserId == "alice").Transcripts.Select(t => t.EventKey));
        Assert.Equal("alice label", snapshot.Participants.Single(p => p.NativeUserId == "alice").DisplayName);
        Assert.Equal(snapshot.Transcripts, snapshot.Participants.SelectMany(p => p.Transcripts)
            .OrderBy(t => t.StartedAt).ThenBy(t => t.Sequence));
    }

    [Fact]
    public void SpeechIsReadOnlyThroughTheRouteItWasCapturedForAndAnotherRouteStartsEmpty()
    {
        var clock = new ManualClock(Epoch.AddMinutes(1));
        using var store = new ChannelVoiceContextStore(Settings(), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice"));
        var first = Utterance(session, "alice", "first owner's");
        Assert.True(store.TryCapture(account, first, out var one));
        Assert.True(store.Append(account, one!, first, "First owner's speech", Route));

        // The room's binding was deleted and another owner bound it (or the same binding was reopened): the live
        // roster is the room's, the speech and the names transcription attached are not.
        var next = new ChannelVoiceContextRoute(Guid.NewGuid(), 1);
        var foreign = store.Read(account, Room, next)!;
        Assert.Empty(foreign.Transcripts);
        Assert.Equal(0, foreign.EvictedTranscripts);
        var participant = Assert.Single(foreign.Participants);
        Assert.Null(participant.DisplayName);
        Assert.Empty(participant.Transcripts);
        Assert.Null(Assert.Single(store.ReadParticipants(account, Room, next)!.Participants).DisplayName);
        Assert.Null(Assert.Single(store.ReadParticipants(account, Room, Route with { Generation = 2 })!.Participants).DisplayName);
        Assert.Single(store.Read(account, Room, Route)!.Transcripts);

        // The first capture for the new route drops what was captured before it.
        var second = Utterance(session, "alice", "second owner's", 2);
        Assert.True(store.TryCapture(account, second, out var two));
        Assert.True(store.Append(account, two!, second, "Second owner's speech", next));
        Assert.Equal("second owner's", Assert.Single(store.Read(account, Room, next)!.Transcripts).EventKey);
        Assert.Empty(store.Read(account, Room, Route)!.Transcripts);
    }

    [Fact]
    public void DepartureRetentionRejoinAndExpiryUseControlledClock()
    {
        var clock = new ManualClock(Epoch.AddMinutes(1));
        using var store = new ChannelVoiceContextStore(Settings(("DepartedParticipantRetentionMinutes", "2")), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice", "bob"));
        var utterance = Utterance(session, "alice", "one");
        Assert.True(store.TryCapture(account, utterance, out var token));
        Assert.True(store.Append(account, token!, utterance, "Recent speech", Route));
        store.Observe(account, 1, session, Session("bob"));
        var left = store.Read(account, Room, Route)!.Participants.Single(p => p.NativeUserId == "alice");
        Assert.False(left.Connected);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, left.LeftAt);
        clock.Advance(TimeSpan.FromMinutes(1));
        store.Observe(account, 1, session, Session("alice", "bob"));
        var rejoined = store.Read(account, Room, Route)!.Participants.Single(p => p.NativeUserId == "alice");
        Assert.True(rejoined.Connected);
        Assert.Null(rejoined.LeftAt);
        Assert.Single(rejoined.Transcripts);
        store.Observe(account, 1, session, Session("bob"));
        clock.Advance(TimeSpan.FromMinutes(2));
        var expired = store.Read(account, Room, Route)!;
        Assert.DoesNotContain(expired.Participants, p => p.NativeUserId == "alice");
        Assert.Empty(expired.Transcripts);
        Assert.False(store.Append(account, token!, utterance, "Late STT", Route));
    }

    [Fact]
    public void TranscriptTtlAndZeroDepartureRetentionAreIndependent()
    {
        var clock = new ManualClock(Epoch.AddSeconds(30));
        using var store = new ChannelVoiceContextStore(Settings(("TranscriptRetentionMinutes", "1"),
            ("DepartedParticipantRetentionMinutes", "0")), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice", "bob"));
        var utterance = Utterance(session, "alice", "one");
        Assert.True(store.TryCapture(account, utterance, out var token));
        Assert.True(store.Append(account, token!, utterance, "One", Route));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Empty(store.Read(account, Room, Route)!.Transcripts);
        Assert.Equal(2, store.Read(account, Room, Route)!.Participants.Count);
        store.Observe(account, 1, session, Session("bob"));
        Assert.Single(store.Read(account, Room, Route)!.Participants);
    }

    [Fact]
    public void EpochRuntimeOwnerAndRoomChangesCannotAcceptStaleTranscriptions()
    {
        using var store = new ChannelVoiceContextStore(Settings(), new ManualClock(Epoch.AddMinutes(1)));
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice"));
        var utterance = Utterance(session, "alice", "one");
        Assert.True(store.TryCapture(account, utterance, out var token));
        Assert.Null(store.Read(account with { StateNamespace = Guid.NewGuid() }, Room, Route));
        Assert.Null(store.Read(account, Room with { ScopeId = "foreign" }, Route));
        Assert.Null(store.Read(account, Room with { ConversationId = "foreign" }, Route));
        Assert.False(store.TryCapture(account, utterance with { NativeUserId = "unknown" }, out _));
        store.Observe(account, 1, Guid.NewGuid(), Session("alice"));
        Assert.False(store.IsSessionCurrent(account, token!));
        Assert.False(store.Append(account, token!, utterance, "Stale", Route));
        store.Observe(account, 2, session, Session("alice"));
        Assert.False(store.Append(account, token!, utterance, "Old runtime", Route));
        store.RemoveAccount(account.Id, 1);
        store.RemoveScope(account.Id, Room.ScopeId, 1);
        Assert.NotNull(store.Read(account, Room, Route));
        store.Observe(account, 1, null, new("disconnected"));
        Assert.NotNull(store.Read(account, Room, Route));
        store.Observe(account, 2, null, new("disconnected"));
        Assert.Null(store.Read(account, Room, Route));
        Assert.False(store.Append(account, token!, utterance, "After leave", Route));
    }

    [Fact]
    public void CapacityEvictsOldestSpeechAndSnapshotsRemainIndependent()
    {
        using var store = new ChannelVoiceContextStore(Settings(("MaxTranscriptsPerChannel", "2"),
            ("MaxTranscriptCharactersPerChannel", "6")), new ManualClock(Epoch.AddMinutes(1)));
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice"));
        ChannelVoiceContextSnapshot? earlier = null;
        foreach (var second in new[] { 2, 3, 1 })
        {
            var utterance = Utterance(session, "alice", "event" + second, second);
            Assert.True(store.TryCapture(account, utterance, out var token));
            Assert.True(store.Append(account, token!, utterance, "abc", Route));
            earlier ??= store.Read(account, Room, Route);
        }
        var snapshot = store.Read(account, Room, Route)!;
        Assert.Equal(new[] { "event2", "event3" }, snapshot.Transcripts.Select(t => t.EventKey));
        Assert.Equal(1, snapshot.EvictedTranscripts);
        Assert.Single(earlier!.Transcripts);
        var oversized = Utterance(session, "alice", "oversize");
        Assert.True(store.TryCapture(account, oversized, out var oversizedToken));
        Assert.False(store.Append(account, oversizedToken!, oversized, "1234567", Route));
        var afterRejection = store.Read(account, Room, Route)!;
        Assert.Equal(snapshot.Transcripts, afterRejection.Transcripts);
        Assert.Equal(1, afterRejection.EvictedTranscripts);
        Assert.Equal(1, afterRejection.RejectedTranscripts);
        Assert.True(store.IsSessionCurrent(account, oversizedToken!));
    }

    [Fact]
    public void RemovalBindingRetirementAndListenLossClearOnlyTheirAccount()
    {
        using var store = new ChannelVoiceContextStore(Settings(), new ManualClock(Epoch));
        var one = Account();
        var two = Account();
        store.Observe(one, 1, Guid.NewGuid(), Session("alice"));
        store.Observe(two, 1, Guid.NewGuid(), Session("bob"));
        store.RemoveScope(one.Id, "another-scope");
        Assert.NotNull(store.Read(one, Room, Route));
        store.RemoveScope(one.Id, Room.ScopeId);
        Assert.Null(store.Read(one, Room, Route));
        Assert.NotNull(store.Read(two, Room, Route));
        store.Observe(one, 1, Guid.NewGuid(), Session("alice"));
        store.RetainTargets(one.Id, []);
        Assert.Null(store.Read(one, Room, Route));
        Assert.NotNull(store.Read(two, Room, Route));
        store.Observe(two, 1, Guid.NewGuid(), Session("bob") with { CanListen = false, MediaState = "publishReady" });
        Assert.Null(store.Read(two, Room, Route));
        store.Observe(one, 1, Guid.NewGuid(), Session("alice"));
        store.RemoveAccount(one.Id);
        Assert.Null(store.Read(one, Room, Route));
    }

    [Theory]
    [InlineData("TranscriptRetentionMinutes", "0")]
    [InlineData("DepartedParticipantRetentionMinutes", "-1")]
    [InlineData("MaxRetainedParticipants", "10001")]
    [InlineData("MaxTranscriptsPerChannel", "no")]
    [InlineData("MaxTranscriptCharactersPerChannel", "0")]
    public void InvalidRetentionConfigurationFailsExplicitly(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => new ChannelVoiceContextStore(Settings((key, value))));

    [Fact]
    public void ParticipantExhaustionRetiresContextRatherThanSilentlyLosingSpeakers()
    {
        using var store = new ChannelVoiceContextStore(Settings(("MaxRetainedParticipants", "1")), new ManualClock(Epoch));
        var account = Account();
        Assert.Throws<ChannelProtocolException>(() => store.Observe(account, 1, Guid.NewGuid(), Session("alice", "bob")));
        Assert.Null(store.Read(account, Room, Route));
    }

    [Fact]
    public void ZeroDepartureRetentionAllowsParticipantReplacementAtCapacity()
    {
        using var store = new ChannelVoiceContextStore(Settings(("MaxRetainedParticipants", "1"),
            ("DepartedParticipantRetentionMinutes", "0")), new ManualClock(Epoch.AddMinutes(1)));
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice"));
        var utterance = Utterance(session, "alice", "one");
        Assert.True(store.TryCapture(account, utterance, out var token));
        Assert.True(store.Append(account, token!, utterance, "Recent speech", Route));

        store.Observe(account, 1, session, Session("bob"));

        var snapshot = store.Read(account, Room, Route)!;
        Assert.Equal("bob", Assert.Single(snapshot.Participants).NativeUserId);
        Assert.Empty(snapshot.Transcripts);
        Assert.Equal(1, snapshot.EvictedTranscripts);
        Assert.False(store.Append(account, token!, utterance, "After immediate departure", Route));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ExpiredParticipantRejoinCannotResurrectPriorCapture(int retentionMinutes)
    {
        var clock = new ManualClock(Epoch.AddMinutes(1));
        using var store = new ChannelVoiceContextStore(Settings(("DepartedParticipantRetentionMinutes",
            retentionMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture))), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice", "bob"));
        var utterance = Utterance(session, "alice", "old");
        Assert.True(store.TryCapture(account, utterance, out var oldToken));
        store.Observe(account, 1, session, Session("bob"));
        clock.Advance(TimeSpan.FromMinutes(retentionMinutes));
        Assert.True(store.IsSessionCurrent(account, oldToken!));
        Assert.False(store.Append(account, oldToken!, utterance, "Expired before rejoin", Route));

        store.Observe(account, 1, session, Session("alice", "bob"));

        Assert.True(store.IsSessionCurrent(account, oldToken!));
        Assert.False(store.Append(account, oldToken!, utterance, "Expired capture", Route));
        Assert.Empty(store.Read(account, Room, Route)!.Transcripts);
        var fresh = Utterance(session, "alice", "fresh");
        Assert.True(store.TryCapture(account, fresh, out var freshToken));
        Assert.True(store.IsSessionCurrent(account, freshToken!));
        Assert.True(store.Append(account, freshToken!, fresh, "Current capture", Route));
        Assert.Equal("fresh", Assert.Single(store.Read(account, Room, Route)!.Transcripts).EventKey);
    }

    [Fact]
    public void OverlappingSpeechExpiresByEndTimeAtTheExactBoundary()
    {
        var clock = new ManualClock(Epoch.AddSeconds(40));
        using var store = new ChannelVoiceContextStore(Settings(("TranscriptRetentionMinutes", "1")), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice"));
        foreach (var (key, start, end) in new[] { ("middle", 10, 12), ("last", 20, 25), ("first", 0, 35) })
        {
            var utterance = Utterance(session, "alice", key) with
            {
                StartedAt = Epoch.AddSeconds(start),
                EndedAt = Epoch.AddSeconds(end),
                OccurredAt = Epoch.AddSeconds(end)
            };
            Assert.True(store.TryCapture(account, utterance, out var token));
            Assert.True(store.Append(account, token!, utterance, key, Route));
        }
        Assert.Equal(new[] { "first", "middle", "last" }, store.Read(account, Room, Route)!.Transcripts.Select(t => t.EventKey));
        clock.Advance(TimeSpan.FromSeconds(32) - TimeSpan.FromTicks(1));
        Assert.Equal(3, store.Read(account, Room, Route)!.Transcripts.Count);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(new[] { "first", "last" }, store.Read(account, Room, Route)!.Transcripts.Select(t => t.EventKey));
        clock.Advance(TimeSpan.FromSeconds(13));
        Assert.Equal("first", Assert.Single(store.Read(account, Room, Route)!.Transcripts).EventKey);
        clock.Advance(TimeSpan.FromSeconds(10));
        var expired = store.Read(account, Room, Route)!;
        Assert.Empty(expired.Transcripts);
        Assert.Equal(3, expired.EvictedTranscripts);
    }

    [Fact]
    public void CapacityRemovesOneOldestPrefixAndKeepsTheRemainingExpiry()
    {
        var clock = new ManualClock(Epoch.AddSeconds(20));
        using var store = new ChannelVoiceContextStore(Settings(("TranscriptRetentionMinutes", "1"),
            ("MaxTranscriptCharactersPerChannel", "6")), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice"));
        for (var i = 0; i < 6; i++)
        {
            var utterance = Utterance(session, "alice", "event" + i, i * 2);
            Assert.True(store.TryCapture(account, utterance, out var token));
            Assert.True(store.Append(account, token!, utterance, i == 5 ? "123456" : "x", Route));
        }
        var snapshot = store.Read(account, Room, Route)!;
        Assert.Equal("event5", Assert.Single(snapshot.Transcripts).EventKey);
        Assert.Equal(5, snapshot.EvictedTranscripts);
        clock.Advance(TimeSpan.FromSeconds(41)); // An evicted entry's expiry must not remove its successor.
        Assert.Single(store.Read(account, Room, Route)!.Transcripts);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(store.Read(account, Room, Route)!.Transcripts);
        Assert.Equal(6, store.Read(account, Room, Route)!.EvictedTranscripts);
    }

    [Fact]
    public void DepartedSpeakersAreBulkRemovedWithoutReorderingSurvivingHistory()
    {
        var clock = new ManualClock(Epoch.AddSeconds(20));
        using var store = new ChannelVoiceContextStore(Settings(("DepartedParticipantRetentionMinutes", "0"),
            ("MaxTranscriptCharactersPerChannel", "10")), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice", "bob", "carol"));
        var speakers = new[] { "alice", "bob", "carol" };
        for (var i = 0; i < 6; i++)
        {
            var utterance = Utterance(session, speakers[i % 3], "event" + i, i);
            Assert.True(store.TryCapture(account, utterance, out var token));
            Assert.True(store.Append(account, token!, utterance, "x", Route));
        }
        store.Observe(account, 1, session, Session("bob"));
        var survivor = Utterance(session, "bob", "later", 10);
        Assert.True(store.TryCapture(account, survivor, out var captured));
        Assert.True(store.Append(account, captured!, survivor, "1234567", Route));
        var snapshot = store.Read(account, Room, Route)!;
        Assert.Equal(new[] { "event1", "event4", "later" }, snapshot.Transcripts.Select(t => t.EventKey));
        Assert.Equal(4, snapshot.EvictedTranscripts);
        Assert.Equal("bob", Assert.Single(snapshot.Participants).NativeUserId);
    }

    [Fact]
    public void RejoinAndClockRollbackCannotPostponeAnotherTranscriptExpiry()
    {
        var clock = new ManualClock(Epoch.AddSeconds(20));
        using var store = new ChannelVoiceContextStore(Settings(("TranscriptRetentionMinutes", "1"),
            ("DepartedParticipantRetentionMinutes", "1")), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice"));
        var later = Utterance(session, "alice", "later", 14);
        Assert.True(store.TryCapture(account, later, out var laterToken));
        Assert.True(store.Append(account, laterToken!, later, "Later", Route));
        store.Observe(account, 1, session, Session());
        clock.Advance(TimeSpan.FromSeconds(-10));
        store.Observe(account, 1, session, Session("alice"));
        var earlier = Utterance(session, "alice", "earlier", 1);
        Assert.True(store.TryCapture(account, earlier, out var earlierToken));
        Assert.True(store.Append(account, earlierToken!, earlier, "Earlier", Route));
        clock.Advance(TimeSpan.FromSeconds(52));
        Assert.Equal("later", Assert.Single(store.Read(account, Room, Route)!.Transcripts).EventKey);
        clock.Advance(TimeSpan.FromSeconds(13));
        Assert.Empty(store.Read(account, Room, Route)!.Transcripts);
        Assert.True(Assert.Single(store.Read(account, Room, Route)!.Participants).Connected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetentionArithmeticSupportsTheFullUtcDateRange(bool maximum)
    {
        var instant = DateTime.SpecifyKind(maximum ? DateTime.MaxValue : DateTime.MinValue, DateTimeKind.Utc);
        using var store = new ChannelVoiceContextStore(Settings(("TranscriptRetentionMinutes", "1440"),
            ("DepartedParticipantRetentionMinutes", "0")), new ManualClock(instant));
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice") with { JoinedAt = instant });
        var utterance = Utterance(session, "alice", "edge") with
        {
            StartedAt = instant,
            EndedAt = instant,
            OccurredAt = instant
        };
        Assert.True(store.TryCapture(account, utterance, out var token));
        Assert.True(store.Append(account, token!, utterance, "Speech", Route));
        Assert.Single(store.Read(account, Room, Route)!.Transcripts);
        store.Observe(account, 1, session, Session() with { JoinedAt = instant });
        var departed = store.Read(account, Room, Route)!;
        Assert.Empty(departed.Participants);
        Assert.Empty(departed.Transcripts);
        Assert.Equal(1, departed.EvictedTranscripts);
    }

    // The bridge's pcm16Wave: a 44-byte header and 16 kHz mono 16-bit samples, each sample's value its index.
    internal static byte[] Wave(double seconds, int sampleRate = 16_000, short fill = 0)
    {
        var samples = (int)(seconds * sampleRate);
        var wave = new byte[44 + samples * 2];
        "RIFF"u8.CopyTo(wave);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(4), (uint)(36 + samples * 2));
        "WAVEfmt "u8.CopyTo(wave.AsSpan(8));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(16), 16);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(20), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(22), 1);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(24), (uint)sampleRate);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(28), (uint)sampleRate * 2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(32), 2);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(wave.AsSpan(34), 16);
        "data"u8.CopyTo(wave.AsSpan(36));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(wave.AsSpan(40), (uint)samples * 2);
        for (var index = 0; index < samples; index++)
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(wave.AsSpan(44 + index * 2), fill);
        return wave;
    }

    [Fact]
    public void EachSpeakersUtteranceAudioIsKeptFiveMinutesInMemoryAndDroppedWhenTheyLeave()
    {
        var clock = new ManualClock(Epoch.AddSeconds(30));
        using var store = new ChannelVoiceContextStore(Settings(), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice", "bob"));
        void Say(string user, string key, int second, byte[]? wave)
        {
            var utterance = Utterance(session, user, key, second);
            Assert.True(store.TryCapture(account, utterance, out var token));
            Assert.True(store.Append(account, token!, utterance, "words", Route, wave));
        }
        Say("alice", "a1", 0, Wave(1, fill: 1));
        Say("alice", "a2", 10, Wave(2, fill: 2));
        Say("bob", "b1", 5, Wave(1, fill: 3));
        // A file that is not the bridge's canonical PCM WAV is not kept; its transcript still is.
        var odd = Wave(1);
        odd[34] = 8;
        Say("bob", "b2", 6, odd);
        Say("bob", "b3", 7, null);

        // Found by the visible name as the prefix shows it, case ignored; oldest first.
        var alice = store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "ALICE LABEL")!;
        Assert.Equal("alice label", alice.Name);
        Assert.Equal((16_000, 1), (alice.SampleRate, alice.Channels));
        Assert.Equal([32_000, 64_000], alice.Pcm!.Select(pcm => pcm.Length));
        Assert.Equal(2, alice.Pcm![1][0]);
        Assert.Single(store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "bob label")!.Pcm!);
        var unknown = store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "carol")!;
        Assert.Null(unknown.Pcm);
        Assert.Equal(["alice label", "bob label"], unknown.Speakers);
        // Another route (another owner's binding, a reopened one) reads none; another account or room reads nothing.
        Assert.Null(store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route with { Generation = 2 }, "alice label")!.Pcm);
        Assert.Null(store.ReadSpeechAudio(account.Id, Guid.NewGuid(), Room, Route, "alice label"));
        Assert.Null(store.ReadSpeechAudio(account.Id, account.StateNamespace, new("scope", "other"), Route, "alice label"));

        // Five minutes after an utterance ends, its audio is gone; the later one stays until its own five minutes.
        clock.Advance(TimeSpan.FromMinutes(5).Subtract(TimeSpan.FromSeconds(28)));
        Assert.Equal([64_000], store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "alice label")!.Pcm!.Select(pcm => pcm.Length));
        Assert.NotNull(store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "bob label")!.Pcm);

        // Leaving the room drops the speaker's audio at once (the transcript follows the departed-participant rule).
        store.Observe(account, 1, session, Session("alice"));
        var gone = store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "bob label")!;
        Assert.Null(gone.Pcm);
        Assert.Equal(["alice label"], gone.Speakers);
        Assert.NotEmpty(store.Read(account, Room, Route)!.Participants.Single(p => p.NativeUserId == "bob").Transcripts);
        // Rejoining starts from nothing.
        store.Observe(account, 1, session, Session("alice", "bob"));
        Assert.Null(store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "bob label")!.Pcm);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "alice label")!.Pcm);
    }

    [Fact]
    public void SpeechAudioLeavesMemoryAtItsExpiryInAQuietRoomAndALateUtteranceOfSomeoneWhoLeftKeepsNone()
    {
        var clock = new ManualClock(Epoch.AddSeconds(30));
        using var store = new ChannelVoiceContextStore(Settings(), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice", "bob"));
        var timer = Assert.Single(clock.Timers);
        Assert.Null(timer.Due);
        var late = Utterance(session, "bob", "b1", 20);
        Assert.True(store.TryCapture(account, late, out var bobToken));
        var said = Utterance(session, "alice", "a1", 10);
        Assert.True(store.TryCapture(account, said, out var aliceToken));
        Assert.True(store.Append(account, aliceToken!, said, "words", Route, Wave(1)));
        // Armed for alice's utterance: five minutes after it ended (second 11).
        Assert.Equal(Epoch.AddSeconds(11) + ChannelVoiceContextStore.SpeechAudioRetention, timer.Due!.Value.UtcDateTime);

        // Bob leaves before his utterance is transcribed: its transcript is kept, its audio is not, so a rejoin has none.
        store.Observe(account, 1, session, Session("alice"));
        Assert.True(store.Append(account, bobToken!, late, "words", Route, Wave(1)));
        store.Observe(account, 1, session, Session("alice", "bob"));
        Assert.Null(store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "bob label")!.Pcm);

        // Nothing else happens in the room; the timer alone drops alice's audio when it expires and arms for nothing.
        clock.Advance(ChannelVoiceContextStore.SpeechAudioRetention);
        Assert.Null(timer.Due);
        Assert.Null(store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "alice label")!.Pcm);
    }

    [Fact]
    public void ARoomKeepsAtMostItsSpeechBudgetDroppingTheOldestAudioFirst()
    {
        var clock = new ManualClock(Epoch.AddSeconds(100));
        using var store = new ChannelVoiceContextStore(Settings(), clock);
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice", "bob"));
        // 60 s utterances (1.92 MB each): 35 of them pass the room's 64 MiB.
        var wave = Wave(60);
        for (var index = 0; index < 36; index++)
        {
            var utterance = Utterance(session, index % 2 == 0 ? "alice" : "bob", $"u{index}", index);
            Assert.True(store.TryCapture(account, utterance, out var token));
            Assert.True(store.Append(account, token!, utterance, "words", Route, wave));
        }
        var held = new[] { "alice label", "bob label" }
            .Sum(name => store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, name)!.Pcm!.Sum(pcm => (long)pcm.Length));
        Assert.True(held <= ChannelVoiceContextStore.MaxSpeechAudioBytesPerRoom);
        Assert.Equal(34, (int)(held / (wave.Length - 44)));
        // The two oldest (u0 alice, u1 bob) went: alice keeps 17, bob 17.
        Assert.Equal(17, store.ReadSpeechAudio(account.Id, account.StateNamespace, Room, Route, "alice label")!.Pcm!.Count);
    }

    private sealed class ManualClock(DateTime utc) : TimeProvider
    {
        private DateTimeOffset _now = new(utc);
        internal List<ManualTimer> Timers { get; } = [];
        public override DateTimeOffset GetUtcNow() => _now;

        // Timers fire, in due order, as the clock passes their due time.
        internal void Advance(TimeSpan duration)
        {
            var end = _now + duration;
            while (Timers.Where(timer => timer.Due is { } due && due <= end).MinBy(timer => timer.Due) is { } next)
            {
                _now = next.Due!.Value;
                next.Due = null;
                next.Callback(next.State);
            }
            _now = end;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            timer.Change(dueTime, period);
            Timers.Add(timer);
            return timer;
        }
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        internal DateTimeOffset? Due { get; set; }
        internal TimerCallback Callback => callback;
        internal object? State => state;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetUtcNow() + dueTime;
            return true;
        }

        public void Dispose() => Due = null;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
