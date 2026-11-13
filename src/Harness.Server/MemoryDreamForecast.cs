// When Dreaming will next review one conversation, and why not sooner: the scheduler's own
// rules (MemoryMaintenanceStore.EnsureDueRunsAsync) applied to the evidence maintenance status
// reads. A run is created at the first scheduling scan of a local day D when the conversation
// has no active run, no failure and no assessment on or after D, and evidence due by D: an open
// page available by D, or a turn finished by D (its full pages are read that night, the rest once
// the conversation has been idle MemoryMaintenanceStore.DreamIdlePeriod).
internal static class MemoryDreamForecast
{
    // Why the next run is when it is.
    internal const string Running = "running";              // a run is processing now
    internal const string Queued = "queued";                // a run waits for the maintenance worker
    internal const string Due = "due";                      // the next scheduling scan creates the run
    internal const string AfterFailure = "after_failure";   // the last run failed; the next midnight retries
    internal const string NextMidnight = "next_midnight";   // new messages finished after today's run time, or a tail waits for the conversation to be idle
    internal const string NextStage = "next_stage";         // an open page continues at the next midnight (usually a deferred skill review)
    internal const string None = "none";                    // nothing the scheduler acts on

    internal sealed record Forecast(string State, DateTime? NextRunAt);

    internal static Forecast For(
        MemoryMaintenanceStore.DreamTranscriptStatus transcript, DateTime nowUtc, TimeZoneInfo zone)
    {
        if (transcript.ActiveStatus == "processing") return new(Running, null);
        if (transcript.ActiveStatus == "pending") return new(Queued, null);
        var pagesAt = transcript.OpenPages > 0 ? transcript.NextEligibleAt : null;
        var messagesAt = transcript.NewMessages > 0 ? transcript.NewMessagesEligibleAt : null;
        var pagesFirst = pagesAt is { } page && (messagesAt is not { } message || page <= message);
        if ((pagesFirst ? pagesAt : messagesAt) is not { } evidenceAt) return new(None, null);

        var byEvidence = DayAtOrAfter(evidenceAt, zone);
        var afterAssessment = transcript.LastAssessmentAt is { } assessed
            ? LocalDays.NextDayStart(assessed, zone) : DateTime.MinValue;
        var afterFailure = transcript.LastFailureAt is { } failed
            ? LocalDays.NextDayStart(failed, zone) : DateTime.MinValue;
        var next = Later(byEvidence, Later(afterAssessment, afterFailure));
        if (next <= LocalDays.DayStart(nowUtc, zone)) return new(Due, null);
        if (afterFailure == next && afterFailure > byEvidence) return new(AfterFailure, next);
        if (pagesFirst) return new(NextStage, next);
        return new(NextMidnight, next);
    }

    // The first day start at or after the instant.
    private static DateTime DayAtOrAfter(DateTime instantUtc, TimeZoneInfo zone) =>
        LocalDays.DayStart(instantUtc, zone) == instantUtc ? instantUtc : LocalDays.NextDayStart(instantUtc, zone);

    private static DateTime Later(DateTime left, DateTime right) => left >= right ? left : right;
}
