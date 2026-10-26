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
        "its final reply was tool-call markup returned as text, which did not run. Send a new message to continue.";
}
