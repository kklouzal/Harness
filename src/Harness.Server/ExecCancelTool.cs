internal static class ExecCancelTool
{
    internal const string Name = "exec_cancel";

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Cancel one queued or running background exec job owned by this conversation or a delegated child in the current parent scope.",
        ExecStatusTool.JobIdArgumentsSchema);

    internal static bool TryParseArguments(string json, out Guid jobId, out string? error) =>
        ExecStatusTool.TryParseJobIdArguments(json, out jobId, out error, "cancel");
}
