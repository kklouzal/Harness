using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelVoiceContextTests
{
    private static readonly DateTime Epoch = new(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ChannelVoiceTarget Room = new("scope", "room");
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
        Assert.True(store.Append(account, three!, tied, "Tie"));
        Assert.True(store.Append(account, two!, second, "Other speaker"));
        Assert.True(store.Append(account, one!, first, "First"));
        Assert.False(store.Append(account, one!, first, "Duplicate"));
        var snapshot = Assert.IsType<ChannelVoiceContextSnapshot>(store.Read(account, Room));
        Assert.Equal(new[] { "second", "first", "tied" }, snapshot.Transcripts.Select(t => t.EventKey));
        Assert.Equal(new[] { "first", "tied" }, snapshot.Participants.Single(p => p.NativeUserId == "alice").Transcripts.Select(t => t.EventKey));
        Assert.Equal("alice label", snapshot.Participants.Single(p => p.NativeUserId == "alice").DisplayName);
        Assert.Equal(snapshot.Transcripts, snapshot.Participants.SelectMany(p => p.Transcripts)
            .OrderBy(t => t.StartedAt).ThenBy(t => t.Sequence));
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
        Assert.True(store.Append(account, token!, utterance, "Recent speech"));
        store.Observe(account, 1, session, Session("bob"));
        var left = store.Read(account, Room)!.Participants.Single(p => p.NativeUserId == "alice");
        Assert.False(left.Connected);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, left.LeftAt);
        clock.Advance(TimeSpan.FromMinutes(1));
        store.Observe(account, 1, session, Session("alice", "bob"));
        var rejoined = store.Read(account, Room)!.Participants.Single(p => p.NativeUserId == "alice");
        Assert.True(rejoined.Connected);
        Assert.Null(rejoined.LeftAt);
        Assert.Single(rejoined.Transcripts);
        store.Observe(account, 1, session, Session("bob"));
        clock.Advance(TimeSpan.FromMinutes(2));
        var expired = store.Read(account, Room)!;
        Assert.DoesNotContain(expired.Participants, p => p.NativeUserId == "alice");
        Assert.Empty(expired.Transcripts);
        Assert.False(store.Append(account, token!, utterance, "Late STT"));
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
        Assert.True(store.Append(account, token!, utterance, "One"));
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Empty(store.Read(account, Room)!.Transcripts);
        Assert.Equal(2, store.Read(account, Room)!.Participants.Count);
        store.Observe(account, 1, session, Session("bob"));
        Assert.Single(store.Read(account, Room)!.Participants);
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
        Assert.Null(store.Read(account with { StateNamespace = Guid.NewGuid() }, Room));
        Assert.Null(store.Read(account, Room with { ScopeId = "foreign" }));
        Assert.Null(store.Read(account, Room with { ConversationId = "foreign" }));
        Assert.False(store.TryCapture(account, utterance with { NativeUserId = "unknown" }, out _));
        store.Observe(account, 1, Guid.NewGuid(), Session("alice"));
        Assert.False(store.IsSessionCurrent(account, token!));
        Assert.False(store.Append(account, token!, utterance, "Stale"));
        store.Observe(account, 2, session, Session("alice"));
        Assert.False(store.Append(account, token!, utterance, "Old runtime"));
        store.RemoveAccount(account.Id, 1);
        store.RemoveScope(account.Id, Room.ScopeId, 1);
        Assert.NotNull(store.Read(account, Room));
        store.Observe(account, 1, null, new("disconnected"));
        Assert.NotNull(store.Read(account, Room));
        store.Observe(account, 2, null, new("disconnected"));
        Assert.Null(store.Read(account, Room));
        Assert.False(store.Append(account, token!, utterance, "After leave"));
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
            Assert.True(store.Append(account, token!, utterance, "abc"));
            earlier ??= store.Read(account, Room);
        }
        var snapshot = store.Read(account, Room)!;
        Assert.Equal(new[] { "event2", "event3" }, snapshot.Transcripts.Select(t => t.EventKey));
        Assert.Equal(1, snapshot.EvictedTranscripts);
        Assert.Single(earlier!.Transcripts);
        var oversized = Utterance(session, "alice", "oversize");
        Assert.True(store.TryCapture(account, oversized, out var oversizedToken));
        Assert.False(store.Append(account, oversizedToken!, oversized, "1234567"));
        var afterRejection = store.Read(account, Room)!;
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
        Assert.NotNull(store.Read(one, Room));
        store.RemoveScope(one.Id, Room.ScopeId);
        Assert.Null(store.Read(one, Room));
        Assert.NotNull(store.Read(two, Room));
        store.Observe(one, 1, Guid.NewGuid(), Session("alice"));
        store.RetainTargets(one.Id, []);
        Assert.Null(store.Read(one, Room));
        Assert.NotNull(store.Read(two, Room));
        store.Observe(two, 1, Guid.NewGuid(), Session("bob") with { CanListen = false, MediaState = "publishReady" });
        Assert.Null(store.Read(two, Room));
        store.Observe(one, 1, Guid.NewGuid(), Session("alice"));
        store.RemoveAccount(one.Id);
        Assert.Null(store.Read(one, Room));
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
        Assert.Null(store.Read(account, Room));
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
        Assert.True(store.Append(account, token!, utterance, "Recent speech"));

        store.Observe(account, 1, session, Session("bob"));

        var snapshot = store.Read(account, Room)!;
        Assert.Equal("bob", Assert.Single(snapshot.Participants).NativeUserId);
        Assert.Empty(snapshot.Transcripts);
        Assert.Equal(1, snapshot.EvictedTranscripts);
        Assert.False(store.Append(account, token!, utterance, "After immediate departure"));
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
        Assert.False(store.Append(account, oldToken!, utterance, "Expired before rejoin"));

        store.Observe(account, 1, session, Session("alice", "bob"));

        Assert.True(store.IsSessionCurrent(account, oldToken!));
        Assert.False(store.Append(account, oldToken!, utterance, "Expired capture"));
        Assert.Empty(store.Read(account, Room)!.Transcripts);
        var fresh = Utterance(session, "alice", "fresh");
        Assert.True(store.TryCapture(account, fresh, out var freshToken));
        Assert.True(store.IsSessionCurrent(account, freshToken!));
        Assert.True(store.Append(account, freshToken!, fresh, "Current capture"));
        Assert.Equal("fresh", Assert.Single(store.Read(account, Room)!.Transcripts).EventKey);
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
            Assert.True(store.Append(account, token!, utterance, key));
        }
        Assert.Equal(new[] { "first", "middle", "last" }, store.Read(account, Room)!.Transcripts.Select(t => t.EventKey));
        clock.Advance(TimeSpan.FromSeconds(32) - TimeSpan.FromTicks(1));
        Assert.Equal(3, store.Read(account, Room)!.Transcripts.Count);
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal(new[] { "first", "last" }, store.Read(account, Room)!.Transcripts.Select(t => t.EventKey));
        clock.Advance(TimeSpan.FromSeconds(13));
        Assert.Equal("first", Assert.Single(store.Read(account, Room)!.Transcripts).EventKey);
        clock.Advance(TimeSpan.FromSeconds(10));
        var expired = store.Read(account, Room)!;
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
            Assert.True(store.Append(account, token!, utterance, i == 5 ? "123456" : "x"));
        }
        var snapshot = store.Read(account, Room)!;
        Assert.Equal("event5", Assert.Single(snapshot.Transcripts).EventKey);
        Assert.Equal(5, snapshot.EvictedTranscripts);
        clock.Advance(TimeSpan.FromSeconds(41)); // An evicted entry's expiry must not remove its successor.
        Assert.Single(store.Read(account, Room)!.Transcripts);
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(store.Read(account, Room)!.Transcripts);
        Assert.Equal(6, store.Read(account, Room)!.EvictedTranscripts);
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
            Assert.True(store.Append(account, token!, utterance, "x"));
        }
        store.Observe(account, 1, session, Session("bob"));
        var survivor = Utterance(session, "bob", "later", 10);
        Assert.True(store.TryCapture(account, survivor, out var captured));
        Assert.True(store.Append(account, captured!, survivor, "1234567"));
        var snapshot = store.Read(account, Room)!;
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
        Assert.True(store.Append(account, laterToken!, later, "Later"));
        store.Observe(account, 1, session, Session());
        clock.Advance(TimeSpan.FromSeconds(-10));
        store.Observe(account, 1, session, Session("alice"));
        var earlier = Utterance(session, "alice", "earlier", 1);
        Assert.True(store.TryCapture(account, earlier, out var earlierToken));
        Assert.True(store.Append(account, earlierToken!, earlier, "Earlier"));
        clock.Advance(TimeSpan.FromSeconds(52));
        Assert.Equal("later", Assert.Single(store.Read(account, Room)!.Transcripts).EventKey);
        clock.Advance(TimeSpan.FromSeconds(13));
        Assert.Empty(store.Read(account, Room)!.Transcripts);
        Assert.True(Assert.Single(store.Read(account, Room)!.Participants).Connected);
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
        Assert.True(store.Append(account, token!, utterance, "Speech"));
        Assert.Single(store.Read(account, Room)!.Transcripts);
        store.Observe(account, 1, session, Session() with { JoinedAt = instant });
        var departed = store.Read(account, Room)!;
        Assert.Empty(departed.Participants);
        Assert.Empty(departed.Transcripts);
        Assert.Equal(1, departed.EvictedTranscripts);
    }

    private sealed class ManualClock(DateTime utc) : TimeProvider
    {
        private DateTimeOffset _now = new(utc);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan duration) => _now += duration;
    }
}
