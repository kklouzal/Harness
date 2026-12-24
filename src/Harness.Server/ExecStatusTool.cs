using System.Text.Json;

internal static class ExecStatusTool
{
    internal const string Name = "exec_status";
    internal const int MaxWaitSeconds = 30;

    internal static readonly JsonElement JobIdArgumentsSchema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            job_id = new { type = "string", format = "uuid" }
        },
        required = new[] { "job_id" },
        additionalProperties = false
    });

    internal static readonly JsonElement ArgumentsSchema = JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            job_id = new { type = "string", format = "uuid", description = "Background exec job ID from exec or exec_history; not a cron job or subagent ID." },
            wait_seconds = new
            {
                type = "integer",
                minimum = 0,
                maximum = MaxWaitSeconds,
                description = "Seconds to wait for the requested state; default 0 returns immediately."
            },
            wait_until = new
            {
                type = "string",
                @enum = new[] { "terminal", "started" },
                @default = "terminal",
                description = "started: dispatch/terminal, not readiness."
            },
            tail_bytes = new
            {
                type = "integer",
                minimum = 0,
                maximum = ExecJobStore.TailBytes,
                @default = ExecJobStore.TailBytes,
                description = "Bytes/tail; 0: metadata only."
            }
        },
        required = new[] { "job_id" },
        additionalProperties = false
    });

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Inspect a background exec job's status and output tails by its returned job_id, in this conversation or " +
        "accessible child scope. Use wait_seconds instead of rapid polling. queued is unstarted; running is not " +
        "service-ready. Check exit_code and error for success; settlement unconfirmed: processes may still run. " +
        "Reading an ended job acknowledges its completion notice, not task success.",
        ArgumentsSchema, RequiresStrictArguments: false);

    internal static bool TryParseArguments(
        string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        if (!TryParse(
                json, allowStatusOptions: true,
                out var jobId, out var waitSeconds, out var tailBytes, out var waitForStart,
                out error, "status"))
            return false;
        arguments = new(jobId, waitSeconds, tailBytes, waitForStart);
        return true;
    }

    internal static bool TryParseJobIdArguments(
        string json, out Guid jobId, out string? error, string operation) =>
        TryParse(
            json, allowStatusOptions: false,
            out jobId, out _, out _, out _, out error, operation);

    private static bool TryParse(
        string json,
        bool allowStatusOptions,
        out Guid jobId,
        out int waitSeconds,
        out int tailBytes,
        out bool waitForStart,
        out string? error,
        string operation)
    {
        jobId = default;
        waitSeconds = 0;
        tailBytes = ExecJobStore.TailBytes;
        waitForStart = false;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetRawText().Length > 256)
            {
                error = $"Exec {operation} arguments must be a bounded JSON object.";
                return false;
            }
            var foundJobId = false;
            var foundWait = false;
            var foundTailBytes = false;
            var foundWaitUntil = false;
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name == "job_id" && !foundJobId
                    && property.Value.ValueKind == JsonValueKind.String
                    && Guid.TryParse(property.Value.GetString(), out jobId))
                {
                    foundJobId = true;
                    continue;
                }
                if (allowStatusOptions && property.Name == "wait_seconds" && !foundWait
                    && property.Value.ValueKind == JsonValueKind.Number
                    && property.Value.TryGetInt32(out waitSeconds)
                    && waitSeconds is >= 0 and <= MaxWaitSeconds)
                {
                    foundWait = true;
                    continue;
                }
                if (allowStatusOptions && property.Name == "tail_bytes" && !foundTailBytes
                    && property.Value.ValueKind == JsonValueKind.Number
                    && property.Value.TryGetInt32(out tailBytes)
                    && tailBytes is >= 0 and <= ExecJobStore.TailBytes)
                {
                    foundTailBytes = true;
                    continue;
                }
                if (allowStatusOptions && property.Name == "wait_until" && !foundWaitUntil
                    && property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() is "terminal" or "started")
                {
                    foundWaitUntil = true;
                    waitForStart = property.Value.GetString() == "started";
                    continue;
                }
                error = allowStatusOptions
                    ? $"Exec {operation} accepts a UUID 'job_id', whole-number 'wait_seconds' from 0 to {MaxWaitSeconds}, 'wait_until' terminal or started, and whole-number 'tail_bytes' from 0 to {ExecJobStore.TailBytes}."
                    : $"Exec {operation} requires only a valid UUID 'job_id'.";
                return false;
            }
            if (foundJobId) return true;
            error = allowStatusOptions
                ? $"Exec {operation} requires a UUID 'job_id'; optional 'wait_seconds', 'wait_until', and 'tail_bytes' must match their documented bounds."
                : $"Exec {operation} requires only a valid UUID 'job_id'.";
            return false;
        }
        catch (JsonException)
        {
            error = $"Exec {operation} arguments were not valid JSON.";
            return false;
        }
        catch (InvalidOperationException)
        {
            jobId = default;
            waitSeconds = 0;
            tailBytes = ExecJobStore.TailBytes;
            waitForStart = false;
            error = $"Exec {operation} arguments must contain valid Unicode.";
            return false;
        }
    }

    internal sealed record Arguments(Guid JobId, int WaitSeconds, int TailBytes, bool WaitForStart = false);
}
