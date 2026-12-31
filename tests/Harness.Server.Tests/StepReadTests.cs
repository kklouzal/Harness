using Xunit;

namespace Harness.Server.Tests;

public sealed class StepReadTests
{
    private sealed class Clock : TimeProvider
    {
        internal TimeSpan Now { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }

    [Fact]
    public async Task AReadIsTakenOnceWhileItIsFreshAndNeverAfterAFailure()
    {
        var token = TestContext.Current.CancellationToken;
        var (clock, reads, fails) = (new Clock(), 0, false);
        var read = new StepRead<int>(_ => fails ? Task.FromException<int>(new InvalidOperationException()) : Task.FromResult(++reads), clock);
        Assert.Equal(1, await read.GetAsync(token));
        clock.Now += StepRead<int>.FreshFor / 2;
        Assert.Equal(1, await read.GetAsync(token));
        clock.Now += StepRead<int>.FreshFor / 2;
        Assert.Equal(2, await read.GetAsync(token));
        read.Begin(token);
        Assert.Equal(3, await read.GetAsync(token));

        fails = true;
        read.Begin(token);
        fails = false;
        Assert.Equal(4, await read.GetAsync(token));
        fails = true;
        read.Begin(token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => read.GetAsync(token));
    }
}
