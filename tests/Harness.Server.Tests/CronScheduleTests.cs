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

    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static DateTime Utc(int year, int month, int day, int hour, int minute = 0) => new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    [Fact]
    public void ACalendarScheduleKeepsItsWallClockTimeAcrossADaylightSavingChangeAndSkipsUnchosenDays()
    {
        var nine = new TimeOnly(9, 0);
        // Friday 6 March 2026, before 09:00 EST: that day's 09:00 (14:00Z).
        Assert.Equal(Utc(2026, 3, 6, 14), CronSchedule.NextCalendarOccurrence(Utc(2026, 3, 6, 13, 59), nine, CronSchedule.Weekdays, NewYork));
        // At the occurrence itself the next one follows: Monday, after the weekend and the change to EDT, still 09:00 (13:00Z).
        Assert.Equal(Utc(2026, 3, 9, 13), CronSchedule.NextCalendarOccurrence(Utc(2026, 3, 6, 14), nine, CronSchedule.Weekdays, NewYork));
        // Sunday only, from a Wednesday.
        Assert.Equal(Utc(2026, 3, 15, 13), CronSchedule.NextCalendarOccurrence(Utc(2026, 3, 11, 20), nine, 64, NewYork));
        // Next: a future scheduled time stands; a passed one moves to the calendar's next occurrence, not by the interval.
        Assert.Equal(Utc(2026, 3, 9, 13), CronSchedule.Next(Utc(2026, 3, 9, 13), Utc(2026, 3, 6, 15), 60, nine, CronSchedule.Weekdays, NewYork));
        Assert.Equal(Utc(2026, 3, 9, 13), CronSchedule.Next(Utc(2026, 3, 6, 14), Utc(2026, 3, 7, 3), 60, nine, CronSchedule.Weekdays, NewYork));
        Assert.Equal(Utc(2026, 3, 6, 14, 1), CronSchedule.Next(Utc(2026, 3, 6, 14), Utc(2026, 3, 6, 14), 60, null, null, NewYork));
        Assert.Throws<ArgumentOutOfRangeException>(() => CronSchedule.NextCalendarOccurrence(DateTime.UtcNow, nine, 0, NewYork));
    }

    [Fact]
    public void ATimeADaylightSavingChangeSkipsRunsAfterTheGapAndARepeatedTimeRunsOnce()
    {
        // 8 March 2026: 02:00 EST becomes 03:00 EDT, so 02:30 does not exist; the run is at 03:00 EDT (07:00Z).
        Assert.Equal(Utc(2026, 3, 8, 7), CronSchedule.NextCalendarOccurrence(Utc(2026, 3, 8, 5), new TimeOnly(2, 30), CronSchedule.EveryDay, NewYork));
        // 1 November 2026: 01:30 happens twice; the run is at the first (EDT, 05:30Z) and the next is the following day's.
        var first = CronSchedule.NextCalendarOccurrence(Utc(2026, 11, 1, 4), new TimeOnly(1, 30), CronSchedule.EveryDay, NewYork);
        Assert.Equal(Utc(2026, 11, 1, 5, 30), first);
        Assert.Equal(Utc(2026, 11, 2, 6, 30), CronSchedule.NextCalendarOccurrence(first, new TimeOnly(1, 30), CronSchedule.EveryDay, NewYork));
    }

    [Theory]
    [InlineData("weekdays", 31, "weekdays")]
    [InlineData("Daily", 127, "daily")]
    [InlineData("weekends", 96, "sat,sun")]
    [InlineData("mon, Wednesday,fri", 21, "mon,wed,fri")]
    [InlineData("sun", 64, "sun")]
    public void DaysParseFromNamesAndAreDescribedTheSameWay(string text, int weekdays, string described)
    {
        Assert.True(CronSchedule.TryParseDays(text, out var parsed));
        Assert.Equal(weekdays, parsed);
        Assert.Equal(described, CronSchedule.DescribeDays(parsed));
        Assert.Equal($"{described} 09:05", CronSchedule.DescribeCalendar(new TimeOnly(9, 5), parsed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("mo")]
    [InlineData("monx")]
    [InlineData("mon,,fri")]
    [InlineData("someday")]
    public void UnknownDaysAreRefused(string text) => Assert.False(CronSchedule.TryParseDays(text, out _));

    [Theory]
    [InlineData("09:00", true)]
    [InlineData("9:00", true)]
    [InlineData("17:30", true)]
    [InlineData("24:00", false)]
    [InlineData("9am", false)]
    [InlineData("09:00:00", false)]
    [InlineData(null, false)]
    public void ATimeOfDayIsTwentyFourHourHoursAndMinutes(string? text, bool valid) => Assert.Equal(valid, CronSchedule.TryParseTime(text, out _));
}
