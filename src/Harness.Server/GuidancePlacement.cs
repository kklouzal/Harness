// Two independent guidance sources can use one source boundary. Ordering their
// immutable insertion timestamps keeps re-projection from moving a later goal
// notice ahead of an already delivered procedure (or vice versa).
internal static class GuidancePlacement
{
    internal static DateTimeOffset NextTimestamp(IReadOnlyList<HarnessMessage> messages,
        IEnumerable<DateTimeOffset?> retained, DateTimeOffset now)
    {
        var latest = messages.Select(message => message.GuidanceCreatedAt).Concat(retained)
            .Where(value => value is not null).Select(value => value!.Value).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        // PostgreSQL timestamps store microseconds. Use that precision before
        // the first delivery so reloading cannot move a skill across a goal
        // notice whose JSON timestamp retained finer .NET tick precision.
        var selected = now > latest ? now : latest.AddTicks(10);
        var ticks = selected.UtcTicks;
        var remainder = ticks % 10;
        return new DateTimeOffset(remainder == 0 ? ticks : checked(ticks + 10 - remainder), TimeSpan.Zero);
    }

    internal static void OrderAdjacent(List<HarnessMessage> messages)
    {
        static bool Guidance(HarnessMessage message) => message.Kind is HarnessMessageKind.GoalGuidance or HarnessMessageKind.SkillGuidance;
        for (var start = 0; start < messages.Count; start++)
        {
            if (!Guidance(messages[start])) continue;
            var end = start + 1;
            while (end < messages.Count && Guidance(messages[end])) end++;
            // Legacy fragments have no shared timestamp and keep their supplied
            // relative order before new timed additions. Never cross a user,
            // runtime-status or incomplete tool-result boundary.
            var sorted = messages.GetRange(start, end - start)
                .Select((message, order) => (Message: message, Order: order))
                .OrderBy(item => item.Message.GuidanceCreatedAt ?? DateTimeOffset.MinValue)
                .ThenBy(item => item.Order).Select(item => item.Message).ToArray();
            for (var index = 0; index < sorted.Length; index++) messages[start + index] = sorted[index];
            start = end - 1;
        }
    }
}
