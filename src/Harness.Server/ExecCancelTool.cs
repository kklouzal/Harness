internal static class ExecCancelTool
{
    internal const string Name = "exec_cancel";

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Cancel a background job in this conversation or eligible child scope; no undo of effects. Check exec_status for state.",
        ExecStatusTool.JobIdArgumentsSchema);

    internal static bool TryParseArguments(string json, out Guid jobId, out string? error) =>
        ExecStatusTool.TryParseJobIdArguments(json, out jobId, out error, "cancel");
}
