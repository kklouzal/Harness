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

    internal const int EveryDay = 127;
    internal const int Weekdays = 31;

    /// <summary>The next run after an occurrence was due: a calendar schedule's next occurrence, else the interval's.</summary>
    internal static DateTime Next(DateTime scheduledAt, DateTime utcNow, int intervalSeconds, TimeOnly? localTime, int? weekdays, TimeZoneInfo zone) =>
        localTime is { } time && weekdays is { } days
            ? AsUtc(scheduledAt) > AsUtc(utcNow) ? AsUtc(scheduledAt) : NextCalendarOccurrence(utcNow, time, days, zone)
            : AdvanceAfter(scheduledAt, utcNow, intervalSeconds);

    /// <summary>
    /// The first instant after <paramref name="afterUtc"/> at which the zone's wall clock reads <paramref name="localTime"/>
    /// on a day whose bit is set in <paramref name="weekdays"/> (bit 0 Monday .. bit 6 Sunday). A time a daylight-saving
    /// change skips runs at the first instant after the gap; a time it repeats runs once, at its first occurrence.
    /// </summary>
    internal static DateTime NextCalendarOccurrence(DateTime afterUtc, TimeOnly localTime, int weekdays, TimeZoneInfo zone)
    {
        if (weekdays is < 1 or > EveryDay) throw new ArgumentOutOfRangeException(nameof(weekdays));
        var after = AsUtc(afterUtc);
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(after, zone));
        // Today and the seven days after it always hold a chosen weekday; the day before covers a zone whose "today" began late.
        for (var offset = -1; offset <= 8; offset++)
        {
            var day = date.AddDays(offset);
            if ((weekdays & (1 << (((int)day.DayOfWeek + 6) % 7))) == 0) continue;
            var instant = LocalInstant(day, localTime, zone);
            if (instant > after) return instant;
        }
        throw new InvalidOperationException("A calendar schedule has an occurrence within eight days.");
    }

    /// <summary>
    /// The first instant at or after <paramref name="utc"/> inside the active hours: that instant itself while they last,
    /// otherwise the start of the next window. A window belongs to the day it starts on, also past midnight. Its two ends
    /// are instants of the zone, so a daylight-saving change makes a window an hour shorter or longer and moves neither end
    /// on the clock (a skipped time counts as the first one after the gap, a repeated one as its first occurrence).
    /// </summary>
    internal static DateTime FirstActive(DateTime utc, ActiveHours? hours, TimeZoneInfo zone)
    {
        utc = AsUtc(utc);
        if (hours is null) return utc;
        var days = hours.Days ?? EveryDay;
        if (days is < 1 or > EveryDay || (hours.From is null) != (hours.Until is null) || (hours.From is not null && hours.From == hours.Until))
            throw new ArgumentOutOfRangeException(nameof(hours));
        var from = hours.From ?? TimeOnly.MinValue;
        var until = hours.Until ?? TimeOnly.MinValue;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, zone));
        // The window that started yesterday can still last. A chosen weekday comes within a week; two weeks also pass over a
        // window that a daylight-saving gap swallows whole.
        for (var offset = -1; offset <= 14; offset++)
        {
            var day = today.AddDays(offset);
            if ((days & (1 << (((int)day.DayOfWeek + 6) % 7))) == 0) continue;
            var start = LocalInstant(day, from, zone);
            var end = LocalInstant(until > from ? day : day.AddDays(1), until, zone);
            if (utc < end && start < end) return utc > start ? utc : start;
        }
        throw new InvalidOperationException("Active hours have a window within two weeks.");
    }

    /// <summary>A heartbeat's next beat after one was due: one interval on (missed beats are not made up), or the start of
    /// the next active window when that falls outside the active hours.</summary>
    internal static DateTime NextBeat(DateTime scheduledAt, DateTime utcNow, int intervalSeconds, ActiveHours? hours, TimeZoneInfo zone) =>
        FirstActive(AdvanceAfter(scheduledAt, utcNow, intervalSeconds), hours, zone);

    private static DateTime LocalInstant(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        // Skipped by a forward change: the first valid wall-clock minute after it.
        for (var minutes = 0; zone.IsInvalidTime(local) && minutes < 24 * 60; minutes++) local = local.AddMinutes(1);
        // Repeated by a backward change: the earlier of the two instants (the larger offset).
        return zone.IsAmbiguousTime(local)
            ? DateTime.SpecifyKind(local - zone.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc)
            : TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>"weekdays 09:00", "daily 09:00", "mon,wed,fri 18:30": a calendar schedule as the tools and lists name it.</summary>
    internal static string DescribeCalendar(TimeOnly localTime, int weekdays) =>
        $"{DescribeDays(weekdays)} {localTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)}";

    private static readonly string[] DayNames = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    internal static string DescribeDays(int weekdays) => weekdays switch
    {
        EveryDay => "daily",
        Weekdays => "weekdays",
        _ => string.Join(',', DayNames.Where((_, index) => (weekdays & (1 << index)) != 0))
    };

    /// <summary>"daily", "weekdays", or day names separated by commas ("mon,wed,fri"; full names accepted).</summary>
    internal static bool TryParseDays(string? text, out int weekdays)
    {
        weekdays = 0;
        var value = text?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value)) return false;
        if (value is "daily" or "every day" or "everyday") { weekdays = EveryDay; return true; }
        if (value is "weekdays") { weekdays = Weekdays; return true; }
        if (value is "weekends") { weekdays = 96; return true; }
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries))
        {
            var index = Array.FindIndex(DayNames, name => part.Length >= 3 && part.StartsWith(name, StringComparison.Ordinal)
                && "monday tuesday wednesday thursday friday saturday sunday".Split(' ').Any(full => full.StartsWith(part, StringComparison.Ordinal)));
            if (index < 0) { weekdays = 0; return false; }
            weekdays |= 1 << index;
        }
        return weekdays != 0;
    }

    /// <summary>A 24-hour "HH:MM" wall-clock time.</summary>
    internal static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), ["HH:mm", "H:mm"], System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out time);

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
}

/// <summary>When a heartbeat may run, in the instance's time zone: from a wall-clock time until another (both null: all day;
/// an end not after the start is the next day's), on the chosen weekdays (bit 0 Monday .. bit 6 Sunday; null: every day).</summary>
internal sealed record ActiveHours(TimeOnly? From, TimeOnly? Until, int? Days);

internal sealed class CronJobWakeSignal : IDisposable
{
    private sealed class ConsumerSignal : CoalescingWakeSignal;
    private readonly ConsumerSignal _scheduler = new();
    private readonly ConsumerSignal _retirement = new();
    private readonly ConsumerSignal _delivery = new();

    internal void Signal()
    {
        _scheduler.Signal();
        _retirement.Signal();
        _delivery.Signal();
    }

    internal Task<bool> WaitDeliveryAsync(TimeSpan timeout, CancellationToken token) =>
        _delivery.WaitAsync(timeout, token);

    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken token) =>
        _scheduler.WaitAsync(timeout, token);

    internal Task<bool> WaitRetirementAsync(TimeSpan timeout, CancellationToken token) =>
        _retirement.WaitAsync(timeout, token);

    // The hosted consumers and their producers stop before DI retires this owner.
    public void Dispose()
    {
        try { _scheduler.Dispose(); }
        finally
        {
            try { _retirement.Dispose(); }
            finally { _delivery.Dispose(); }
        }
    }
}
