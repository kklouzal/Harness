internal static class ExecCancelTool
{
    internal const string Name = "exec_cancel";

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Cancel an unwanted background job in this conversation/child scope. No undo; check exec_status for " +
        "settlement.",
        ExecStatusTool.JobIdArgumentsSchema, RequiresStrictArguments: false);

    internal static bool TryParseArguments(string json, out Guid jobId, out string? error) =>
        ExecStatusTool.TryParseJobIdArguments(json, out jobId, out error, "cancel");
}
