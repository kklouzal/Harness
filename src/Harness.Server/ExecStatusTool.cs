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
            job_id = new { type = "string", format = "uuid" },
            wait_seconds = new
            {
                type = "integer",
                minimum = 0,
                maximum = MaxWaitSeconds,
                description = "Optional bounded wait for the job to become terminal. Defaults to 0 (return immediately)."
            }
        },
        required = new[] { "job_id" },
        additionalProperties = false
    });

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Read the current state and bounded output tails of one background exec job in this conversation. Optionally wait up to 30 seconds for it to finish.",
        ArgumentsSchema);

    internal static bool TryParseArguments(
        string json, out Arguments? arguments, out string? error)
    {
        arguments = null;
        if (!TryParse(json, allowWait: true, out var jobId, out var waitSeconds, out error, "status"))
            return false;
        arguments = new(jobId, waitSeconds);
        return true;
    }

    internal static bool TryParseJobIdArguments(
        string json, out Guid jobId, out string? error, string operation) =>
        TryParse(json, allowWait: false, out jobId, out _, out error, operation);

    private static bool TryParse(
        string json,
        bool allowWait,
        out Guid jobId,
        out int waitSeconds,
        out string? error,
        string operation)
    {
        jobId = default;
        waitSeconds = 0;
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
            foreach (var property in root.EnumerateObject())
            {
                if (property.Name == "job_id" && !foundJobId
                    && property.Value.ValueKind == JsonValueKind.String
                    && Guid.TryParse(property.Value.GetString(), out jobId))
                {
                    foundJobId = true;
                    continue;
                }
                if (allowWait && property.Name == "wait_seconds" && !foundWait
                    && property.Value.ValueKind == JsonValueKind.Number
                    && property.Value.TryGetInt32(out waitSeconds)
                    && waitSeconds is >= 0 and <= MaxWaitSeconds)
                {
                    foundWait = true;
                    continue;
                }
                error = allowWait
                    ? $"Exec {operation} accepts only a valid UUID 'job_id' and optional whole-number 'wait_seconds' from 0 to {MaxWaitSeconds}."
                    : $"Exec {operation} requires only a valid UUID 'job_id'.";
                return false;
            }
            if (foundJobId) return true;
            error = allowWait
                ? $"Exec {operation} requires a valid UUID 'job_id'; optional 'wait_seconds' must be from 0 to {MaxWaitSeconds}."
                : $"Exec {operation} requires only a valid UUID 'job_id'.";
            return false;
        }
        catch (JsonException)
        {
            error = $"Exec {operation} arguments were not valid JSON.";
            return false;
        }
    }

    internal sealed record Arguments(Guid JobId, int WaitSeconds);
}
