internal static class CronSchedule
{
    internal const int SecondsPerDay = 24 * 60 * 60;
    internal const int MinimumIntervalSeconds = 60;
    internal const int MaximumIntervalSeconds = 365 * SecondsPerDay;
    internal const int MinimumRunDurationSeconds = 60;
    internal const int MaximumRunDurationSeconds = 30 * SecondsPerDay;

    internal static int[] EvenOffsets(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0) return [];
        return Enumerable.Range(0, count)
            .Select(index => (int)((long)index * SecondsPerDay / count))
            .ToArray();
    }

    internal static DateTime FirstAtOrAfterPhase(DateTime utcNow, int offsetSeconds)
    {
        if (offsetSeconds is < 0 or >= SecondsPerDay)
            throw new ArgumentOutOfRangeException(nameof(offsetSeconds));
        utcNow = AsUtc(utcNow);
        var phase = utcNow.Date.AddSeconds(offsetSeconds);
        return phase >= utcNow ? phase : phase.AddDays(1);
    }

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

internal sealed class CronJobWakeSignal : IDisposable
{
    private readonly SemaphoreSlim _pending = new(0, 1);

    internal void Signal()
    {
        try
        {
            _pending.Release();
        }
        catch (SemaphoreFullException)
        {
            // One pending wakeup is enough; PostgreSQL remains the source of truth.
        }
    }

    internal Task<bool> WaitAsync(TimeSpan fallbackInterval, CancellationToken cancellationToken) =>
        _pending.WaitAsync(fallbackInterval, cancellationToken);

    public void Dispose() => _pending.Dispose();
}
