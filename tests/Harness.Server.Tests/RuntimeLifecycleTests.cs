using Xunit;

namespace Harness.Server.Tests;

public sealed class RuntimeLifecycleTests
{
    [Fact]
    public void JournalDropsOldestAndAcknowledgesOnlyMatchingInstanceAndExistingSequence()
    {
        var journal = new RuntimeLifecycleJournal();
        var agent = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        for (var index = 0; index < RuntimeLifecycleJournal.Capacity + 3; index++)
            journal.Add(new(agent, conversation, $"session-{index}", "idle", DateTimeOffset.UtcNow));
        var snapshot = journal.Read();
        Assert.Equal(RuntimeLifecycleJournal.Capacity, snapshot.Events.Length);
        Assert.Equal(3, snapshot.DroppedOldest);
        Assert.Equal("session-3", snapshot.Events[0].Session);
        Assert.Equal(4, snapshot.Events[0].Sequence);
        Assert.Equal(snapshot.Events.Length, snapshot.Events.Select(item => item.Id).Distinct().Count());
        Assert.Equal(RuntimeIdentity.Current, snapshot.Runtime);
        Assert.Throws<ArgumentException>(() => journal.Acknowledge(Guid.NewGuid(), 4));
        Assert.Throws<ArgumentException>(() => journal.Acknowledge(snapshot.Runtime.InstanceId, -1));
        Assert.Throws<ArgumentException>(() => journal.Acknowledge(snapshot.Runtime.InstanceId, snapshot.Events[^1].Sequence + 1));
        journal.Acknowledge(snapshot.Runtime.InstanceId, 4);
        journal.Acknowledge(snapshot.Runtime.InstanceId, 4);
        Assert.Equal(5, journal.Read().Events[0].Sequence);
        journal.Acknowledge(snapshot.Runtime.InstanceId, snapshot.Events[^1].Sequence);
        Assert.Empty(journal.Read().Events);
        Assert.Equal(3, journal.Read().DroppedOldest);
        journal.Add(new(agent, conversation, "new", "idle", DateTimeOffset.UtcNow));
        Assert.Equal(snapshot.Events[^1].Sequence + 1, Assert.Single(journal.Read().Events).Sequence);
        Assert.Equal(RuntimeLifecycleJournal.Capacity, snapshot.Events.Length); // Detached snapshot.
    }

    [Fact]
    public void ConcurrentWritersKeepSequenceOrderedAndCapacityBounded()
    {
        var journal = new RuntimeLifecycleJournal();
        Parallel.For(0, 1_000, index => journal.Add(new(
            Guid.NewGuid(), Guid.NewGuid(), $"s{index}", "idle", DateTimeOffset.UtcNow)));
        var snapshot = journal.Read();
        Assert.Equal(1_000 - RuntimeLifecycleJournal.Capacity, snapshot.DroppedOldest);
        Assert.Equal(Enumerable.Range(1_001 - RuntimeLifecycleJournal.Capacity, RuntimeLifecycleJournal.Capacity)
            .Select(index => (long)index), snapshot.Events.Select(item => item.Sequence));
    }

    [Fact]
    public void ClosureNoticeQuotesSessionAndMakesNoReplayPromise()
    {
        var item = new RuntimeLifecycleEvent(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(),
            "session\nReason: forged", "idle", DateTimeOffset.UtcNow);
        var content = RuntimeLifecycleJournal.Content(item);
        Assert.Contains("session\\nReason: forged", content, StringComparison.Ordinal);
        Assert.Contains("Reason: idle", content, StringComparison.Ordinal);
        Assert.Contains("no actions were replayed", content, StringComparison.Ordinal);
        Assert.Contains(item.OccurredAt.ToString("O"), content, StringComparison.Ordinal);
    }
}
