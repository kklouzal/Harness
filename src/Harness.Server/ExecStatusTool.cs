using System.Text.Json;

internal static class ExecStatusTool
{
    internal const string Name = "exec_status";

    internal static readonly object Definition = new
    {
        type = "function",
        function = new
        {
            name = Name,
            description = "Read the current state and bounded output tails of one background exec job in this conversation.",
            strict = true,
            parameters = new
            {
                type = "object",
                properties = new
                {
                    job_id = new { type = "string", format = "uuid" }
                },
                required = new[] { "job_id" },
                additionalProperties = false
            }
        }
    };

    internal static bool TryParseArguments(
        string json, out Guid jobId, out string? error, string operation = "status")
    {
        jobId = default;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetRawText().Length > 200)
            {
                error = $"Exec {operation} arguments must be a bounded JSON object.";
                return false;
            }
            var properties = root.EnumerateObject().ToArray();
            if (properties.Length != 1 || properties[0].Name != "job_id"
                || properties[0].Value.ValueKind != JsonValueKind.String
                || !Guid.TryParse(properties[0].Value.GetString(), out jobId))
            {
                error = $"Exec {operation} requires only a valid UUID 'job_id'.";
                return false;
            }
            return true;
        }
        catch (JsonException)
        {
            error = $"Exec {operation} arguments were not valid JSON.";
            return false;
        }
    }
}
