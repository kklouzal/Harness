// Local calendar days of a time zone, as UTC instants. A day starts at the first instant
// whose local date is that date: usually local midnight, the end of the gap when a
// daylight-saving change skips midnight, and the first occurrence when a change repeats it.
// Days are 23, 24 or 25 hours long (more or less in rarer zones), never a fixed 24 hours.
internal static class LocalDays
{
    // Wider than any day plus any offset change, so the search bounds always hold.
    private static readonly TimeSpan SearchWindow = TimeSpan.FromDays(3);

    // The start of the local day that contains the instant.
    internal static DateTime DayStart(DateTime instantUtc, TimeZoneInfo zone)
    {
        var instant = AsUtc(instantUtc);
        return FirstInstantOf(LocalDate(instant, zone), instant - SearchWindow, instant, zone);
    }

    // The start of the first local day after the one that contains the instant.
    internal static DateTime NextDayStart(DateTime instantUtc, TimeZoneInfo zone)
    {
        var instant = AsUtc(instantUtc);
        return FirstInstantOf(LocalDate(instant, zone).AddDays(1), instant, instant + SearchWindow, zone);
    }

    private static DateOnly LocalDate(DateTime instantUtc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(instantUtc, zone));

    // The earliest instant in (before, notBefore] whose local date is at least the given
    // date, by bisection over UTC ticks: exact to the tick, and it needs no knowledge of
    // the zone's transition rules. Local dates never move backwards in tzdata zones.
    private static DateTime FirstInstantOf(DateOnly date, DateTime before, DateTime notBefore, TimeZoneInfo zone)
    {
        long low = before.Ticks, high = notBefore.Ticks;
        while (high - low > 1)
        {
            var middle = low + (high - low) / 2;
            if (LocalDate(new DateTime(middle, DateTimeKind.Utc), zone) >= date) high = middle;
            else low = middle;
        }
        return new DateTime(high, DateTimeKind.Utc);
    }

    private static DateTime AsUtc(DateTime value) => value.Kind == DateTimeKind.Utc
        ? value
        : throw new ArgumentException("Local days are computed from UTC instants.", nameof(value));
}
