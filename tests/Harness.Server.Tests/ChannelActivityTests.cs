using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harness.Server.Tests;

public sealed class ChannelActivityTests
{
    [Fact]
    public void TrackerUsesStableMembershipAndProviderSilenceWithoutCounterDrift()
    {
        using var wake = new ChannelActivityWakeSignal();
        var time = new ManualTimeProvider(
            new DateTimeOffset(2026, 8, 31, 12, 0, 0, TimeSpan.Zero));
        var tracker = new RunActivityTracker(wake, time);
        var run = Guid.NewGuid();

        tracker.BeginProviderTurn(run);
        time.Advance(TimeSpan.FromSeconds(21));
        var delayed = tracker.Read(run);
        Assert.True(delayed.ProviderAwaiting);
        Assert.Equal(0, delayed.ActiveSubagentCount);

        tracker.ApplySubagent(run, new("agent-1", HarnessSubagentActivityKind.Started));
        tracker.ApplySubagent(run, new("agent-1", HarnessSubagentActivityKind.Started));
        tracker.ApplySubagent(run, new("agent-2", HarnessSubagentActivityKind.Started));
        Assert.Equal(2, tracker.Read(run).ActiveSubagentCount);
        tracker.ApplySubagent(run, new("unknown", HarnessSubagentActivityKind.Stopped));
        tracker.ApplySubagent(run, new("agent-1", HarnessSubagentActivityKind.Stopped));
        Assert.Equal(1, tracker.Read(run).ActiveSubagentCount);

        tracker.ProviderProgress(run, responding: true);
        Assert.True(tracker.Read(run).Responding);
        tracker.Complete(run);
        Assert.Equal(new(false, null, false, 0), tracker.Read(run));
    }

    // Every wake is a full reconciliation pass of the activity worker, and progress arrives for every
    // streamed delta and read: only progress that can change the shown activity may wake it.
    [Fact]
    public async Task SteadyProviderProgressDoesNotWakeTheWorkerForEveryDelta()
    {
        using var wake = new ChannelActivityWakeSignal();
        var time = new ManualTimeProvider(
            new DateTimeOffset(2026, 8, 31, 12, 0, 0, TimeSpan.Zero));
        var tracker = new RunActivityTracker(wake, time);
        var run = Guid.NewGuid();
        async Task<bool> Woken() => await wake.WaitAsync(TimeSpan.Zero, TestContext.Current.CancellationToken);

        tracker.ProviderProgress(run);
        Assert.True(await Woken()); // a turn the tracker did not know
        tracker.EndProviderTurn(run);
        Assert.True(await Woken());
        tracker.ProviderProgress(run);
        Assert.True(await Woken()); // awaiting again
        for (var delta = 0; delta < 200; delta++)
        {
            time.Advance(TimeSpan.FromMilliseconds(20));
            tracker.ProviderProgress(run);
        }
        Assert.False(await Woken());
        tracker.ProviderProgress(run, responding: true);
        Assert.True(await Woken()); // the first response
        tracker.ProviderProgress(run, responding: true);
        Assert.False(await Woken());

        // Silence long enough to show as a provider delay: the next progress must clear it at once.
        time.Advance(TimeSpan.FromSeconds(ChannelActivityWorker.MinimumProviderDelaySeconds));
        tracker.ProviderProgress(run, responding: true);
        Assert.True(await Woken());
        Assert.Equal(new(true, time.GetTimestamp(), true, 0), tracker.Read(run));
    }

    [Fact]
    public void ContextCheckpointClearsOnlyTheContinuingRunsNativeSubagentMembership()
    {
        using var wake = new ChannelActivityWakeSignal();
        var time = new ManualTimeProvider(
            new DateTimeOffset(2026, 8, 31, 12, 0, 0, TimeSpan.Zero));
        var tracker = new RunActivityTracker(wake, time);
        var run = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        tracker.BeginProviderTurn(run);
        tracker.ProviderProgress(run, responding: true);
        tracker.ApplySubagent(run, new("old-thread-agent", HarnessSubagentActivityKind.Started));
        tracker.ApplySubagent(unrelated, new("other-agent", HarnessSubagentActivityKind.Started));
        tracker.EndProviderTurn(run);
        var before = tracker.Read(run);

        tracker.ContextCheckpointCompleted(run);
        tracker.ContextCheckpointCompleted(Guid.NewGuid()); // Does not create phantom activity.

        Assert.Equal(before with { ActiveSubagentCount = 0 }, tracker.Read(run));
        Assert.Equal(1, tracker.Read(unrelated).ActiveSubagentCount);
        tracker.BeginProviderTurn(run);
        tracker.ApplySubagent(run, new("fresh-thread-agent", HarnessSubagentActivityKind.Started));
        tracker.ApplySubagent(run, new("old-thread-agent", HarnessSubagentActivityKind.Stopped));
        Assert.Equal(1, tracker.Read(run).ActiveSubagentCount);
    }

    [Fact]
    public void DesiredActivityHasStablePrecedenceAndLatencyTracksProviderSilence()
    {
        using var wake = new ChannelActivityWakeSignal();
        var time = new ManualTimeProvider(
            new DateTimeOffset(2026, 8, 31, 12, 0, 0, TimeSpan.Zero));
        var tracker = new RunActivityTracker(wake, time);
        var worker = new ChannelActivityWorker(
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = "Host=unused",
                    ["Channels:Activity:ProviderDelaySeconds"] = "20"
                }).Build(),
            new ChannelAdapterCatalog([]), tracker, wake,
            new DatabaseInitializationReadiness(), time,
            NullLogger<ChannelActivityWorker>.Instance);
        var projection = Projection("queued");

        Assert.Equal(new(ChannelTurnPhase.Seen), worker.DesiredActivity(projection));
        tracker.BeginProviderTurn(projection.RunId!.Value);
        Assert.Equal(new(ChannelTurnPhase.Thinking),
            worker.DesiredActivity(projection with { RunStatus = "running" }));
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(new(ChannelTurnPhase.Thinking, IsProviderDelayed: true),
            worker.DesiredActivity(projection with { RunStatus = "running" }));

        tracker.ProviderProgress(projection.RunId!.Value, responding: true);
        Assert.Equal(new(ChannelTurnPhase.Responding),
            worker.DesiredActivity(projection with { RunStatus = "running" }));
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(new(ChannelTurnPhase.Responding, IsProviderDelayed: true),
            worker.DesiredActivity(projection with { RunStatus = "running" }));

        tracker.ApplySubagent(projection.RunId!.Value,
            new("agent", HarnessSubagentActivityKind.Started));
        Assert.Equal(new(ChannelTurnPhase.UsingTools, false, 1),
            worker.DesiredActivity(projection with
            {
                RunStatus = "running",
                HasActiveTools = true
            }));
        Assert.Equal(new(ChannelTurnPhase.Compacting, false, 1),
            worker.DesiredActivity(projection with
            {
                RunStatus = "running",
                HasActiveTools = true,
                IsCompacting = true
            }));

        tracker.Complete(projection.RunId!.Value);
        Assert.Equal(new(ChannelTurnPhase.Responding),
            worker.DesiredActivity(projection with
            {
                RunStatus = "succeeded",
                DeliveryStatus = "queued"
            }));
        Assert.Equal(ChannelTurnActivity.None,
            worker.DesiredActivity(projection with
            {
                RunStatus = "succeeded",
                DeliveryStatus = "indeterminate"
            }));
        Assert.Equal(ChannelTurnActivity.None,
            worker.DesiredActivity(projection with
            {
                RunStatus = "cancelled",
                DeliveryStatus = null
            }));
        Assert.Equal(ChannelTurnActivity.None,
            worker.DesiredActivity(projection with
            {
                RunId = null,
                RunStatus = "cancelled",
                DeliveryStatus = null
            }));
    }

    [Fact]
    public void ProviderSilenceIsElapsedTimeThatWallClockStepsDoNotChange()
    {
        using var wake = new ChannelActivityWakeSignal();
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 8, 31, 12, 0, 0, TimeSpan.Zero));
        var tracker = new RunActivityTracker(wake, time);
        var worker = new ChannelActivityWorker(
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = "Host=unused",
                    ["Channels:Activity:ProviderDelaySeconds"] = "20"
                }).Build(),
            new ChannelAdapterCatalog([]), tracker, wake,
            new DatabaseInitializationReadiness(), time,
            NullLogger<ChannelActivityWorker>.Instance);
        var running = Projection("queued") with { RunStatus = "running" };
        tracker.BeginProviderTurn(running.RunId!.Value);

        // Forward: an hour of wall clock is not an hour of silence.
        time.StepWallClock(TimeSpan.FromHours(1));
        Assert.Equal(new(ChannelTurnPhase.Thinking), worker.DesiredActivity(running));
        // Backward: twenty real seconds of silence still show the delay.
        time.StepWallClock(TimeSpan.FromHours(-2));
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(new(ChannelTurnPhase.Thinking, IsProviderDelayed: true), worker.DesiredActivity(running));
    }

    [Fact]
    public void ActivityConfigurationAndSubagentIdentifiersFailClosed()
    {
        using var wake = new ChannelActivityWakeSignal();
        var time = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var tracker = new RunActivityTracker(wake, time);
        Assert.Throws<ProviderProtocolException>(() => tracker.ApplySubagent(
            Guid.NewGuid(), new(" ", HarnessSubagentActivityKind.Started)));
        var run = Guid.NewGuid();
        for (var index = 0; index < 1_000; index++)
            tracker.ApplySubagent(run,
                new($"agent-{index}", HarnessSubagentActivityKind.Started));
        Assert.Throws<ProviderProtocolException>(() => tracker.ApplySubagent(
            run, new("one-too-many", HarnessSubagentActivityKind.Started)));
        Assert.Throws<InvalidOperationException>(() => new ChannelActivityWorker(
            new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Postgres"] = "Host=unused",
                    ["Channels:Activity:ProviderDelaySeconds"] = "1"
                }).Build(),
            new ChannelAdapterCatalog([]), tracker, wake,
            new DatabaseInitializationReadiness(), time,
            NullLogger<ChannelActivityWorker>.Instance));
    }

    private static ChannelActivityProjection Projection(string status)
    {
        var eventId = Guid.NewGuid();
        var owner = Guid.NewGuid();
        return new(eventId, Guid.NewGuid(), owner,
            new(Guid.NewGuid(), owner, "test",
                System.Text.Json.JsonSerializer.SerializeToElement(new { })),
            new("group", new("scope", "channel", null),
                "user", "message", null, DateTime.UtcNow),
            status, false, false, null);
    }

    // One manual clock for both domains: wall time and the monotonic timestamp advance together.
    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        private long _elapsedTicks;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _elapsedTicks;
        internal void Advance(TimeSpan value)
        {
            _now += value;
            _elapsedTicks += value.Ticks;
        }
        // A wall-clock step (NTP correction, manual change): no time elapses.
        internal void StepWallClock(TimeSpan value) => _now += value;
    }
}
