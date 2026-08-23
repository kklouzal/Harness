using System.Text.Json;

internal static class ExecCancelTool
{
    internal const string Name = "exec_cancel";

    internal static readonly object Definition = new
    {
        type = "function",
        function = new
        {
            name = Name,
            description = "Cancel one queued or running background exec job owned by this conversation.",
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

    internal static bool TryParseArguments(string json, out Guid jobId, out string? error) =>
        ExecStatusTool.TryParseArguments(json, out jobId, out error, "cancel");
}
