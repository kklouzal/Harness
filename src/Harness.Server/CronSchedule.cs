internal static class CronSchedule
{
    internal const int SecondsPerDay = 24 * 60 * 60;
    internal const int MinimumIntervalSeconds = 60;
    internal const int MaximumIntervalSeconds = 365 * SecondsPerDay;
    internal const int MinimumRunDurationSeconds = 60;
    internal const int MaximumRunDurationSeconds = 30 * SecondsPerDay;

    internal static DateTime AdvanceAfter(
        DateTime scheduledAt,
        DateTime utcNow,
        int intervalSeconds)
    {
        if (intervalSeconds is < MinimumIntervalSeconds or > MaximumIntervalSeconds)
            throw new ArgumentOutOfRangeException(nameof(intervalSeconds));
        scheduledAt = AsUtc(scheduledAt);
        utcNow = AsUtc(utcNow);
        if (scheduledAt > utcNow) return scheduledAt;

        var intervalTicks = TimeSpan.FromSeconds(intervalSeconds).Ticks;
        var intervals = (utcNow - scheduledAt).Ticks / intervalTicks + 1;
        return scheduledAt.AddTicks(checked(intervals * intervalTicks));
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}

internal sealed class CronJobWakeSignal : CoalescingWakeSignal;
