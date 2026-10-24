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
        var store = new ChannelVoiceContextStore(Settings(), clock);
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
        var store = new ChannelVoiceContextStore(Settings(("DepartedParticipantRetentionMinutes", "2")), clock);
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
        var store = new ChannelVoiceContextStore(Settings(("TranscriptRetentionMinutes", "1"),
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
        var store = new ChannelVoiceContextStore(Settings(), new ManualClock(Epoch.AddMinutes(1)));
        var account = Account();
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("alice"));
        var utterance = Utterance(session, "alice", "one");
        Assert.True(store.TryCapture(account, utterance, out var token));
        Assert.Null(store.Read(account with { OwnerUserId = Guid.NewGuid() }, Room));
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
        var store = new ChannelVoiceContextStore(Settings(("MaxTranscriptsPerChannel", "2"),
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
        var store = new ChannelVoiceContextStore(Settings(), new ManualClock(Epoch));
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
        var store = new ChannelVoiceContextStore(Settings(("MaxRetainedParticipants", "1")), new ManualClock(Epoch));
        var account = Account();
        Assert.Throws<ChannelProtocolException>(() => store.Observe(account, 1, Guid.NewGuid(), Session("alice", "bob")));
        Assert.Null(store.Read(account, Room));
    }

    [Fact]
    public void ZeroDepartureRetentionAllowsParticipantReplacementAtCapacity()
    {
        var store = new ChannelVoiceContextStore(Settings(("MaxRetainedParticipants", "1"),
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
        var store = new ChannelVoiceContextStore(Settings(("DepartedParticipantRetentionMinutes",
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

    private sealed class ManualClock(DateTime utc) : TimeProvider
    {
        private DateTimeOffset _now = new(utc);
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan duration) => _now += duration;
    }
}
