using Xunit;

namespace Harness.Server.Tests;

public sealed class LocalDaysTests
{
    private static DateTime Utc(string value) =>
        DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    private static TimeZoneInfo Zone(string id) => TimeZoneInfo.FindSystemTimeZoneById(id);

    // America/Chicago in 2026: daylight saving starts 8 March at 02:00 (a 23-hour day) and
    // ends 1 November at 02:00 (a 25-hour day). Day starts are local midnights.
    [Theory]
    [InlineData("2026-03-08T12:00:00Z", "2026-03-08T06:00:00Z", "2026-03-09T05:00:00Z")]
    [InlineData("2026-03-08T06:00:00Z", "2026-03-08T06:00:00Z", "2026-03-09T05:00:00Z")]
    [InlineData("2026-03-09T04:59:59Z", "2026-03-08T06:00:00Z", "2026-03-09T05:00:00Z")]
    [InlineData("2026-11-01T05:00:00Z", "2026-11-01T05:00:00Z", "2026-11-02T06:00:00Z")]
    [InlineData("2026-11-02T05:30:00Z", "2026-11-01T05:00:00Z", "2026-11-02T06:00:00Z")]
    [InlineData("2026-07-15T04:59:59Z", "2026-07-14T05:00:00Z", "2026-07-15T05:00:00Z")]
    public void ChicagoDaysFollowDaylightSavingTransitions(string instant, string start, string next)
    {
        var zone = Zone("America/Chicago");
        Assert.Equal(Utc(start), LocalDays.DayStart(Utc(instant), zone));
        Assert.Equal(Utc(next), LocalDays.NextDayStart(Utc(instant), zone));
        Assert.Equal(DateTimeKind.Utc, LocalDays.DayStart(Utc(instant), zone).Kind);
    }

    // Zones whose transitions happen at midnight. America/Santiago skips 6 September 00:00-00:59
    // (the day starts at 01:00) and repeats 4 April 23:00-23:59 (a 25-hour day). America/Havana
    // skips 8 March 00:00-00:59 and repeats 1 November 00:00-00:59 (the day starts at the first).
    [Theory]
    [InlineData("America/Santiago", "2026-09-06T12:00:00Z", "2026-09-06T04:00:00Z")]
    [InlineData("America/Santiago", "2026-09-05T12:00:00Z", "2026-09-05T04:00:00Z")]
    [InlineData("America/Santiago", "2026-04-05T12:00:00Z", "2026-04-05T04:00:00Z")]
    [InlineData("America/Santiago", "2026-04-05T03:30:00Z", "2026-04-04T03:00:00Z")]
    [InlineData("America/Havana", "2026-03-08T12:00:00Z", "2026-03-08T05:00:00Z")]
    [InlineData("America/Havana", "2026-11-01T04:30:00Z", "2026-11-01T04:00:00Z")]
    [InlineData("America/Havana", "2026-11-01T05:30:00Z", "2026-11-01T04:00:00Z")]
    public void MidnightTransitionsStartTheDayAtItsFirstLocalInstant(string zoneId, string instant, string start)
    {
        var zone = Zone(zoneId);
        Assert.Equal(Utc(start), LocalDays.DayStart(Utc(instant), zone));
        // The previous day ends exactly there.
        Assert.Equal(Utc(start), LocalDays.NextDayStart(Utc(start).AddTicks(-1), zone));
    }

    // Every hour of a year in several zones: the day start is the first instant of the instant's
    // local date, the next day start the first instant of a later one, and days chain.
    [Theory]
    [InlineData("America/Chicago")]
    [InlineData("America/Phoenix")]
    [InlineData("America/Santiago")]
    [InlineData("America/Havana")]
    [InlineData("Australia/Lord_Howe")]
    [InlineData("UTC")]
    public void DaysPartitionTheTimeline(string zoneId)
    {
        var zone = Zone(zoneId);
        DateOnly Date(DateTime utc) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));
        for (var instant = Utc("2026-01-01T00:17:00Z"); instant.Year == 2026; instant = instant.AddMinutes(181))
        {
            var start = LocalDays.DayStart(instant, zone);
            var next = LocalDays.NextDayStart(instant, zone);
            Assert.InRange(instant, start, next.AddTicks(-1));
            Assert.Equal(Date(instant), Date(start));
            Assert.True(Date(start.AddTicks(-1)) < Date(instant));
            Assert.True(Date(next) > Date(instant));
            Assert.Equal(next, LocalDays.DayStart(next, zone));
            Assert.InRange(next - start, TimeSpan.FromHours(22), TimeSpan.FromHours(26));
        }
    }

    [Fact]
    public void NonUtcInstantsAreRejected() =>
        Assert.Throws<ArgumentException>(() => LocalDays.DayStart(new DateTime(2026, 1, 1), TimeZoneInfo.Utc));
}
