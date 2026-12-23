// Optional per-agent bound on the provider calls of one deferred-tool run. The
// agent value is copied onto each run at admission, so a later edit never
// changes a run already queued or executing. Null means unlimited.
//
// A step is one accepted provider response. Transport retries and the single
// empty-reasoning reseed repeat the same step and are not counted again.
// Before the last allowed step Harness appends a notice (a Harness-authored
// input append, like the textual tool-call correction) and keeps the request
// otherwise unchanged: the same tool definitions and tool choice, so the
// provider's cached prefix stays valid. Tool calls in that final response are
// answered with failed receipts and never run; the run then ends with
// runs.stop_reason 'step_limit'.
internal static class RunStepLimit
{
    internal const int Minimum = 1;
    internal const int Maximum = 10_000;
    internal const string StopReason = "step_limit";

    internal const string SchemaSql = """
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS step_limit integer;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS step_limit integer;
        ALTER TABLE runs ADD COLUMN IF NOT EXISTS stop_reason text;
        DO $step_limit$ BEGIN
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='agents'::regclass AND conname='agents_step_limit_check') THEN
                ALTER TABLE agents ADD CONSTRAINT agents_step_limit_check
                    CHECK (step_limit IS NULL OR step_limit BETWEEN 1 AND 10000);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='runs'::regclass AND conname='runs_step_limit_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_step_limit_check
                    CHECK (step_limit IS NULL OR step_limit BETWEEN 1 AND 10000);
            END IF;
            IF NOT EXISTS (SELECT 1 FROM pg_constraint
                WHERE conrelid='runs'::regclass AND conname='runs_stop_reason_check') THEN
                ALTER TABLE runs ADD CONSTRAINT runs_stop_reason_check
                    CHECK (stop_reason IS NULL OR stop_reason = 'step_limit');
            END IF;
        END $step_limit$;

        CREATE OR REPLACE FUNCTION snapshot_run_step_limit() RETURNS trigger AS $function$
        BEGIN
            IF NEW.step_limit IS NULL THEN
                SELECT a.step_limit INTO NEW.step_limit
                FROM conversations c
                INNER JOIN agents a ON a.id = c.agent_id AND a.owner_user_id = c.owner_user_id
                WHERE c.id = NEW.conversation_id AND c.owner_user_id = NEW.owner_user_id;
            END IF;
            RETURN NEW;
        END
        $function$ LANGUAGE plpgsql;
        DROP TRIGGER IF EXISTS runs_snapshot_step_limit ON runs;
        CREATE TRIGGER runs_snapshot_step_limit BEFORE INSERT ON runs
            FOR EACH ROW EXECUTE FUNCTION snapshot_run_step_limit();
        """;

    internal static bool IsValid(int? limit) => limit is null or (>= Minimum and <= Maximum);

    internal static string NoticeReceipt(Guid runId) => $"step_limit:{runId:D}";

    internal static string Notice(int limit) =>
        "[Harness step limit]\n" +
        $"This run may make at most {limit} provider {(limit == 1 ? "call" : "calls")} and this reply is the last one. " +
        "The tools are still listed, but no tool call in this reply will run. Reply now with a concise summary " +
        "of what was done, the current status, and the remaining next steps.";

    internal static string ToolRejection(int limit) =>
        $"Not run: this run reached its step limit of {limit} provider {(limit == 1 ? "call" : "calls")}, " +
        "so its final reply cannot use tools.";

    internal static string ToolCallsFailure(string providerLabel, int limit, IEnumerable<string> toolNames) =>
        $"{providerLabel} reached this agent's step limit of {limit} provider {(limit == 1 ? "call" : "calls")}; " +
        $"its final reply requested {string.Join(", ", toolNames.Distinct(StringComparer.Ordinal).Select(name => $"`{name}`"))}, " +
        "which did not run. Send a new message to continue.";

    internal static string TextualToolCallFailure(string providerLabel, int limit) =>
        $"{providerLabel} reached this agent's step limit of {limit} provider {(limit == 1 ? "call" : "calls")}; " +
        "its final reply contained tool-call markup returned as text, which did not run. Send a new message to continue.";
}

// A scheduled (cron) run's maximum duration, as a final reply rather than a silent cancellation. The scheduler cancels a run at
// started_at + max_run_duration_seconds (CronJobStore.CancelTimedOutRunAsync); a run still working then has no result to deliver.
// So once the wrap-up margin before that deadline is reached, the next provider call is the last one, exactly as for the step
// limit (RunStepLimit): the same request with this notice appended, its tool calls answered with failed receipts, its reply the
// run's result. The run's status frame also states the deadline, so the model can pace itself before that.
internal static class ScheduledRunTimeLimit
{
    // A sixth of the limit, at most ten minutes: room for the final call to read the whole context and write the report.
    internal static readonly TimeSpan MaximumWrapUpMargin = TimeSpan.FromMinutes(10);

    internal static TimeSpan WrapUpMargin(int maxRunSeconds) =>
        TimeSpan.FromSeconds(Math.Min(MaximumWrapUpMargin.TotalSeconds, maxRunSeconds / 6d));

    internal static DateTime? WrapUpAt(DateTime? deadline, int? maxRunSeconds) =>
        deadline is { } end && maxRunSeconds is { } seconds ? end - WrapUpMargin(seconds) : null;

    internal static string Minutes(int maxRunSeconds) =>
        $"{Math.Max(1, (int)Math.Round(maxRunSeconds / 60d))}-minute";

    internal static string NoticeReceipt(Guid runId) => $"time_limit:{runId:D}";

    internal static string Notice(int maxRunSeconds) =>
        "[Harness time limit]\n" +
        $"This scheduled run is near its {Minutes(maxRunSeconds)} limit and this reply is the last one. " +
        "The tools are still listed, but no tool call in this reply will run. Reply now with the final result from what " +
        "you have so far, in the format the task asks for, and say briefly what was not covered.";

    internal static string StatusLine(DateTime deadline, int maxRunSeconds, InstanceTimeZone.Value timeZone) =>
        $"Scheduled run: {Minutes(maxRunSeconds)} limit, ends " +
        $"{RuntimeContextStatusService.LocalDateTime(new DateTimeOffset(DateTime.SpecifyKind(deadline, DateTimeKind.Utc)), timeZone)}. " +
        "Pace the work so the final reply is written before then.";

    internal static string ToolRejection(int maxRunSeconds) =>
        $"Not run: this scheduled run reached the end of its {Minutes(maxRunSeconds)} limit, so its final reply cannot use tools.";

    internal static string ToolCallsFailure(string providerLabel, int maxRunSeconds, IEnumerable<string> toolNames) =>
        $"{providerLabel} reached the end of this scheduled run's {Minutes(maxRunSeconds)} limit; its final reply requested " +
        $"{string.Join(", ", toolNames.Distinct(StringComparer.Ordinal).Select(name => $"`{name}`"))}, which did not run.";

    internal static string TextualToolCallFailure(string providerLabel, int maxRunSeconds) =>
        $"{providerLabel} reached the end of this scheduled run's {Minutes(maxRunSeconds)} limit; its final reply contained " +
        "tool-call markup returned as text, which did not run.";
}
