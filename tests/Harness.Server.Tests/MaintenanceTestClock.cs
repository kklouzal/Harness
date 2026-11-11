// Memory maintenance runs on local days (LocalDays). Most maintenance tests share one fixed local day, Shared:
// the zone's midnight falls a minute before this process first used it, so the real clock stays inside that day
// for the whole run. Every run of the day is cut off at DayStart and judges evidence there, so those tests age
// messages relative to DayStart and move rows written during the run more than a day back to make them due.
// Tests of the day boundaries themselves use Manual, a settable clock in a real zone.
internal sealed class MaintenanceTestClock : TimeProvider
{
    internal static readonly MaintenanceTestClock Shared = new();

    private readonly TimeZoneInfo zone;
    private DateTimeOffset? now;

    private MaintenanceTestClock()
    {
        var utc = DateTime.UtcNow.AddMinutes(-1);
        var midnight = new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, DateTimeKind.Utc);
        // Local midnight at that UTC minute: offset = -(time of day), kept within ±12 hours.
        var offset = -midnight.TimeOfDay;
        if (offset < TimeSpan.FromHours(-12)) offset += TimeSpan.FromDays(1);
        zone = TimeZoneInfo.CreateCustomTimeZone("Test/MaintenanceDay", offset, "Test maintenance day", "Test maintenance day");
        DayStart = midnight;
    }

    private MaintenanceTestClock(TimeZoneInfo zone, DateTimeOffset now)
    {
        this.zone = zone;
        this.now = now;
    }

    // A settable clock in a real zone.
    internal static MaintenanceTestClock Manual(string zoneId, DateTimeOffset now) =>
        new(TimeZoneInfo.FindSystemTimeZoneById(zoneId), now);

    // Shared only: the start of its fixed local day.
    internal DateTime DayStart { get; }

    // Manual only.
    internal DateTimeOffset Now
    {
        set => now = this == Shared ? throw new InvalidOperationException("The shared clock is fixed.") : value;
    }

    public override DateTimeOffset GetUtcNow() => now ?? base.GetUtcNow();

    public override TimeZoneInfo LocalTimeZone => zone;
}
