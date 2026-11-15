using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Harness.Server.Tests;

/// <summary>The voice presence timeline Audience's roster reads (docs/channels.md "Audience roster").</summary>
public sealed class ChannelVoicePresenceTests
{
    private static readonly DateTime Epoch = new(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid Account = Guid.Parse("0b6f86a4-4d7e-4b0c-9f0e-7d0d3e9a1c11");
    private static readonly ChannelVoiceRoom Room = new(Account, Guid.Parse("5a1e2b3c-0000-4000-8000-000000000001"), "scope", "room");
    private static readonly ChannelVoiceRoom Other = Room with { ConversationId = "other" };

    private sealed class Clock(DateTime utc) : TimeProvider
    {
        private DateTimeOffset _now = new(utc);
        public override DateTimeOffset GetUtcNow() => _now;
        internal DateTime Now => _now.UtcDateTime;
        internal void Advance(TimeSpan duration) => _now += duration;
    }

    // Who was present, sorted and comma-joined, or null when unknown.
    private static string? At(ChannelVoicePresenceTimeline timeline, DateTime at, ChannelVoiceRoom? room = null) =>
        timeline.PresentAt(room ?? Room, at) is { } present ? string.Join(",", present.Order(StringComparer.Ordinal)) : null;

    [Fact]
    public void JoinsAndLeavesAnswerWhoWasPresentAtATimeAndUnobservedTimesAreUnknown()
    {
        var clock = new Clock(Epoch);
        var timeline = new ChannelVoicePresenceTimeline(clock);
        Assert.Null(At(timeline, Epoch));
        timeline.Observe(Room, ["bot", "ann"]);
        clock.Advance(TimeSpan.FromMinutes(1));
        timeline.Observe(Room, ["bot", "ann", "ben"]);
        clock.Advance(TimeSpan.FromMinutes(1));
        timeline.Observe(Room, ["bot", "ben"]);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(At(timeline, Epoch.AddSeconds(-1))); // before the roster was observed
        Assert.Equal("ann,bot", At(timeline, Epoch.AddSeconds(30)));
        Assert.Equal("ann,ben,bot", At(timeline, Epoch.AddSeconds(90)));
        Assert.Equal("ben,bot", At(timeline, Epoch.AddSeconds(150)));
        Assert.Equal("ben,bot", At(timeline, clock.Now)); // the current roster stays until it changes
        Assert.Null(At(timeline, clock.Now, Other));

        // Lost (left, not listening, bridge down): from then on unknown, earlier times still answered. Observed again:
        // a new span, and the gap stays unknown.
        timeline.Lose(Account);
        var lost = clock.Now;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null(At(timeline, lost.AddSeconds(30)));
        Assert.Equal("ben,bot", At(timeline, lost.AddSeconds(-1)));
        timeline.Observe(Room, ["bot", "cy"]);
        Assert.Null(At(timeline, lost.AddSeconds(30)));
        Assert.Equal("bot,cy", At(timeline, clock.Now));

        // The account moves to another room: the first room's span ends there.
        clock.Advance(TimeSpan.FromMinutes(1));
        timeline.Observe(Other, ["bot", "dee"]);
        Assert.Null(At(timeline, clock.Now));
        Assert.Equal("bot,dee", At(timeline, clock.Now, Other));
        Assert.Equal("bot,cy", At(timeline, clock.Now.AddSeconds(-1)));
    }

    [Fact]
    public void TheTimelineKeepsTwoHoursAndBoundedStaysAndForgetsRatherThanGuesses()
    {
        var clock = new Clock(Epoch);
        var timeline = new ChannelVoicePresenceTimeline(clock);
        timeline.Observe(Room, ["bot", "ann"]);
        clock.Advance(TimeSpan.FromMinutes(10));
        timeline.Observe(Room, ["bot"]);
        clock.Advance(ChannelVoicePresenceTimeline.Retention);
        // Older than the retention: unknown, though the span is still open.
        Assert.Null(At(timeline, Epoch.AddMinutes(5)));
        Assert.Equal("bot", At(timeline, clock.Now.AddMinutes(-1)));

        // More ended stays than the bound: the oldest go and times before the survivors become unknown.
        var start = clock.Now;
        for (var index = 0; index <= ChannelVoicePresenceTimeline.MaxIntervals + 1; index++)
        {
            timeline.Observe(Room, ["bot", $"u{index}"]);
            clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Null(At(timeline, start.AddSeconds(0.5)));
        Assert.Equal("bot,u4000", At(timeline, start.AddSeconds(4000.5)));

        // Rooms are bounded: the least recently observed one that no account observes now is forgotten.
        for (var index = 0; index < ChannelVoicePresenceTimeline.MaxRooms; index++)
            timeline.Observe(new(Guid.NewGuid(), Guid.Empty, "scope", $"r{index}"), ["x"]);
        Assert.NotNull(At(timeline, clock.Now)); // Room is still observed by its account
        timeline.Lose(Account);
        var first = new ChannelVoiceRoom(Guid.NewGuid(), Guid.Empty, "scope", "first");
        timeline.Observe(first, ["y"]);
        Assert.Equal("y", At(timeline, clock.Now, first));
        Assert.Null(At(timeline, clock.Now.AddSeconds(-1))); // Room went first: it was observed least recently
    }

    [Fact]
    public void TheContextStoreFeedsThePresenceTimelineFromTheRostersItAccepts()
    {
        var clock = new Clock(Epoch);
        using var store = new ChannelVoiceContextStore(new ConfigurationBuilder().Build(), clock);
        var account = new ChannelAccountContext(Account, Room.StateNamespace, "cloak", JsonSerializer.SerializeToElement(new { }));
        static ChannelVoiceSession Session(params string[] ids) => new("connected", "scope", "room", Epoch,
            ids.Select(id => new ChannelVoiceParticipant(id, false, false, false, false, false)).ToArray(), true, "duplexReady", true, true);
        var session = Guid.NewGuid();
        store.Observe(account, 1, session, Session("bot", "ann"));
        clock.Advance(TimeSpan.FromSeconds(10));
        store.Observe(account, 1, session, Session("bot"));
        Assert.Equal("ann,bot", At(store.Presence, Epoch.AddSeconds(5)));
        Assert.Equal("bot", At(store.Presence, clock.Now));
        // A disconnected (or unlistened) session and a removed account end the observed span.
        clock.Advance(TimeSpan.FromSeconds(10));
        store.Observe(account, 1, null, new ChannelVoiceSession("disconnected", Participants: []));
        Assert.Null(At(store.Presence, clock.Now));
        clock.Advance(TimeSpan.FromSeconds(10));
        store.Observe(account, 1, session, Session("bot", "cy"));
        clock.Advance(TimeSpan.FromSeconds(10));
        store.RemoveAccount(Account);
        Assert.Equal("bot,cy", At(store.Presence, clock.Now.AddSeconds(-5)));
        Assert.Null(At(store.Presence, clock.Now));
    }
}
