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

    [Fact]
    public void ActiveHoursKeepTheirWallClockTimesAcrossDaylightSavingChanges()
    {
        var office = new ActiveHours(new(9, 0), new(17, 0), CronSchedule.Weekdays);
        // Inside the hours nothing moves; the end is outside. Friday 6 March 2026, EST; Monday is EDT.
        Assert.Equal(Utc(2026, 3, 6, 21, 59), CronSchedule.FirstActive(Utc(2026, 3, 6, 21, 59), office, NewYork));
        Assert.Equal(Utc(2026, 3, 9, 13), CronSchedule.FirstActive(Utc(2026, 3, 6, 22), office, NewYork));
        Assert.Equal(Utc(2026, 3, 9, 13), CronSchedule.FirstActive(Utc(2026, 3, 9, 12, 59), office, NewYork));
        // Back to EST on Sunday 1 November 2026.
        Assert.Equal(Utc(2026, 11, 2, 14), CronSchedule.FirstActive(Utc(2026, 10, 30, 21), office, NewYork));

        // Over midnight, the window belongs to the evening it starts on: Friday's lasts into Saturday, and Sunday has none.
        var nights = new ActiveHours(new(22, 0), new(6, 0), CronSchedule.Weekdays);
        Assert.Equal(Utc(2026, 3, 7, 10, 59), CronSchedule.FirstActive(Utc(2026, 3, 7, 10, 59), nights, NewYork));
        Assert.Equal(Utc(2026, 3, 10, 2), CronSchedule.FirstActive(Utc(2026, 3, 7, 11), nights, NewYork));
        // The night the clocks go forward it is an hour shorter, and still ends at 06:00 on the clock.
        var every = nights with { Days = null };
        Assert.Equal(Utc(2026, 3, 8, 9, 59), CronSchedule.FirstActive(Utc(2026, 3, 8, 9, 59), every, NewYork));
        Assert.Equal(Utc(2026, 3, 9, 2), CronSchedule.FirstActive(Utc(2026, 3, 8, 10), every, NewYork));
        // The hour that comes twice is inside both times; an end in it is the first of the two.
        Assert.Equal(Utc(2026, 11, 1, 6, 30), CronSchedule.FirstActive(Utc(2026, 11, 1, 6, 30), every, NewYork));
        Assert.Equal(Utc(2026, 11, 2, 5), CronSchedule.FirstActive(Utc(2026, 11, 1, 5, 30), new(new(0, 0), new(1, 30), null), NewYork));

        // Days alone; a window the change swallows whole is passed over; no limit is no change.
        Assert.Equal(Utc(2026, 3, 8, 4), CronSchedule.FirstActive(Utc(2026, 3, 8, 3), new(null, null, 64), NewYork) - TimeSpan.FromHours(1));
        Assert.Equal(Utc(2026, 3, 15, 6), CronSchedule.FirstActive(Utc(2026, 3, 8, 6), new(new(2, 0), new(3, 0), 64), NewYork));
        Assert.Equal(Utc(2026, 3, 8, 6), CronSchedule.FirstActive(Utc(2026, 3, 8, 6), null, NewYork));
        Assert.Throws<ArgumentOutOfRangeException>(() => CronSchedule.FirstActive(DateTime.UtcNow, new(new(9, 0), null, null), NewYork));
        Assert.Throws<ArgumentOutOfRangeException>(() => CronSchedule.FirstActive(DateTime.UtcNow, new(new(9, 0), new(9, 0), null), NewYork));

        // The next beat: an interval on, missed ones dropped, or the next window's start.
        Assert.Equal(Utc(2026, 3, 9, 15, 30), CronSchedule.NextBeat(Utc(2026, 3, 9, 13), Utc(2026, 3, 9, 15, 10), 1_800, office, NewYork));
        Assert.Equal(Utc(2026, 3, 10, 13), CronSchedule.NextBeat(Utc(2026, 3, 9, 20, 45), Utc(2026, 3, 9, 20, 46), 1_800, office, NewYork));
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
