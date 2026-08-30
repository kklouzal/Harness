using Xunit;

namespace Harness.Server.Tests;

public sealed class CronScheduleTests
{
    [Theory]
    [InlineData(1, new[] { 0 })]
    [InlineData(2, new[] { 0, 43_200 })]
    [InlineData(3, new[] { 0, 28_800, 57_600 })]
    [InlineData(5, new[] { 0, 17_280, 34_560, 51_840, 69_120 })]
    public void EvenOffsetsDeterministicallySpanOneUtcDay(int count, int[] expected)
    {
        Assert.Equal(expected, CronSchedule.EvenOffsets(count));
        Assert.All(CronSchedule.EvenOffsets(count), offset =>
            Assert.InRange(offset, 0, CronSchedule.SecondsPerDay - 1));
    }

    [Fact]
    public void PhaseCalculationUsesUtcMidnightAndNeverReturnsThePast()
    {
        var beforePhase = new DateTime(2026, 8, 30, 5, 0, 0, DateTimeKind.Utc);
        var afterPhase = new DateTime(2026, 8, 30, 7, 0, 0, DateTimeKind.Utc);

        Assert.Equal(
            new DateTime(2026, 8, 30, 6, 0, 0, DateTimeKind.Utc),
            CronSchedule.FirstAtOrAfterPhase(beforePhase, 6 * 60 * 60));
        Assert.Equal(
            new DateTime(2026, 8, 31, 6, 0, 0, DateTimeKind.Utc),
            CronSchedule.FirstAtOrAfterPhase(afterPhase, 6 * 60 * 60));

    }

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
