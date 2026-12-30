using Xunit;

namespace Harness.Server.Tests;

// Whose turn it is at a device's desktop (docs/execution.md#nodes): the agents of one conversation wait for each other, and
// another conversation is left to the device, which answers desktop_busy at once.
public sealed class DesktopTurnsTests
{
    private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(5);
    private static readonly Guid Device = Guid.NewGuid();

    private sealed class Agent(Guid team) : DesktopTurns.IHolder
    {
        internal int Yields;
        internal bool Recording;
        public Guid Team => team;
        public bool Records(Guid device) => Recording;
        public Task YieldAsync(Guid device)
        {
            Interlocked.Increment(ref Yields);
            return Task.CompletedTask;
        }
    }

    private static Task<(bool Free, IDisposable? Use)> TakeAsync(DesktopTurns turns, Agent agent, int waitMilliseconds = 5_000) =>
        turns.TakeAsync(Device, agent, Idle, TimeSpan.FromMilliseconds(waitMilliseconds), Poll, TestContext.Current.CancellationToken);

    [Fact]
    public async Task AnIdleAgentGivesTheDesktopToTheNextOneAndABusyOneDoesNot()
    {
        var turns = new DesktopTurns(TimeProvider.System);
        var team = Guid.NewGuid();
        var (first, second) = (new Agent(team), new Agent(team));
        var (free, use) = await TakeAsync(turns, first);
        Assert.True(free);

        // In the middle of a call for longer than it may be idle: the other waits as long as it is told to, and gets nothing.
        Assert.False((await TakeAsync(turns, second, 200)).Free);
        Assert.Equal(0, first.Yields);
        use!.Dispose();

        var taken = await TakeAsync(turns, second);
        Assert.True(taken.Free);
        Assert.Equal(1, first.Yields);
        taken.Use!.Dispose();

        // A recording runs between calls, so it counts as use.
        second.Recording = true;
        Assert.False((await TakeAsync(turns, first, 200)).Free);
        second.Recording = false;
        Assert.True((await TakeAsync(turns, first)).Free);
        Assert.Equal(1, second.Yields);
    }

    [Fact]
    public async Task AnAgentWhoseRunEndedIsNotWaitedFor()
    {
        var turns = new DesktopTurns(TimeProvider.System);
        var team = Guid.NewGuid();
        var (first, second) = (new Agent(team), new Agent(team));
        (await TakeAsync(turns, first)).Use!.Dispose();
        turns.Leave(first);
        Assert.True((await TakeAsync(turns, second)).Free);
        Assert.Equal(0, first.Yields);
    }

    [Fact]
    public async Task ACallThatEndsAfterItsRunDoesNotFreeTheDesktopOfTheNextOne()
    {
        var turns = new DesktopTurns(TimeProvider.System);
        var team = Guid.NewGuid();
        var (first, second) = (new Agent(team), new Agent(team));
        var late = (await TakeAsync(turns, first)).Use!;
        turns.Leave(first);
        var (_, use) = await TakeAsync(turns, second);
        late.Dispose();
        Assert.False((await TakeAsync(turns, new Agent(team), 200)).Free);
        Assert.Equal(0, second.Yields);
        use!.Dispose();
    }

    [Fact]
    public async Task WaitingAgentsGetTheirTurnInTheOrderTheyAsked()
    {
        var turns = new DesktopTurns(TimeProvider.System);
        var team = Guid.NewGuid();
        var order = new List<int>();
        var (_, use) = await TakeAsync(turns, new Agent(team));
        var waiting = new List<Task>();
        for (var index = 0; index < 4; index++)
        {
            var number = index;
            waiting.Add(Task.Run(async () =>
            {
                var (free, mine) = await TakeAsync(turns, new Agent(team));
                Assert.True(free);
                lock (order) order.Add(number);
                mine!.Dispose();
            }, TestContext.Current.CancellationToken));
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
        use!.Dispose();
        await Task.WhenAll(waiting);
        Assert.Equal([0, 1, 2, 3], order);
    }

    [Fact]
    public async Task AnotherConversationIsNotQueued()
    {
        var turns = new DesktopTurns(TimeProvider.System);
        var first = new Agent(Guid.NewGuid());
        var (_, use) = await TakeAsync(turns, first);
        var asked = TakeAsync(turns, new Agent(Guid.NewGuid()));
        Assert.True((await asked.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken)).Free);
        Assert.Equal(0, first.Yields);
        use!.Dispose();
    }
}
