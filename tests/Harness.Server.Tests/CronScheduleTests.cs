using Xunit;

namespace Harness.Server.Tests;

public sealed class CronScheduleTests
{
    [Fact]
    public void AdvanceAfterCollapsesEveryMissedOccurrenceIntoOneFutureDueTime()
    {
        var scheduled = new DateTime(2026, 8, 30, 0, 0, 0, DateTimeKind.Utc);
        var now = scheduled.AddMinutes(3).AddSeconds(10);

        Assert.Equal(
            scheduled.AddMinutes(4),
            CronSchedule.AdvanceAfter(scheduled, now, 60));
    }

    [Theory]
    [InlineData(59)]
    [InlineData(31_536_001)]
    public void InvalidCadenceFailsClosed(int intervalSeconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CronSchedule.AdvanceAfter(DateTime.UtcNow, DateTime.UtcNow, intervalSeconds));
    }
}
