using System.Text;
using System.Text.Json;

internal static class ExecInteractiveTool
{
    internal const string Name = "exec_interactive";
    internal const int DefaultRows = 24;
    internal const int DefaultColumns = 80;
    internal const int MinimumDimension = 1;
    internal const int MaximumDimension = 500;
    internal const int DefaultWaitSeconds = 30;
    internal const int MaximumWaitSeconds = 30;
    internal const int MaxInputBytes = 16 * 1024;
    internal const int MaxResultOutputBytes = 32 * 1024;
    internal const int MaxSessionOutputBytes = 1024 * 1024;
    internal const int MaxSessions = 8;
    internal static readonly TimeSpan MaxSessionLifetime = TimeSpan.FromHours(1);

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Run a command that requires a terminal or ongoing stdin. Use exec for ordinary commands " +
        "and large output. The merged terminal stream and session are private to this run.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    @enum = new[] { "start", "interact", "close" },
                    description = "Start, interact with, or close a terminal session."
                },
                command = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ExecTool.MaxCommandLength,
                    description = "Bash command required only for start. TERM defaults to dumb."
                },
                session_id = new
                {
                    type = "string",
                    format = "uuid",
                    description = "ID returned by start; required for interact and close."
                },
                input = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxInputBytes,
                    description = "Interact input, up to 16384 UTF-8 bytes. \\u0003 is Ctrl-C; \\u0004 is Ctrl-D."
                },
                offset = new
                {
                    type = "integer",
                    minimum = 0,
                    maximum = MaxSessionOutputBytes,
                    description = "For interact/close, pass the prior next_offset byte cursor."
                },
                wait_seconds = new
                {
                    type = "integer",
                    minimum = 0,
                    maximum = MaximumWaitSeconds,
                    @default = DefaultWaitSeconds,
                    description = "For start/interact, wait for output or state; 0 returns immediately."
                },
                rows = new
                {
                    type = "integer",
                    minimum = MinimumDimension,
                    maximum = MaximumDimension,
                    @default = DefaultRows,
                    description = "Initial or updated rows."
                },
                columns = new
                {
                    type = "integer",
                    minimum = MinimumDimension,
                    maximum = MaximumDimension,
                    @default = DefaultColumns,
                    description = "Initial or updated columns."
                }
            },
            required = new[] { "action" },
            additionalProperties = false
        }));

    internal static bool TryParseArguments(
        string argumentsJson,
        out Arguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        string? parseError = null;
        bool Invalid(string message)
        {
            parseError = message;
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Invalid("Interactive exec arguments must be a JSON object.");

            string? action = null;
            string? command = null;
            Guid? sessionId = null;
            string? input = null;
            long? offset = null;
            var waitSeconds = DefaultWaitSeconds;
            int? rows = null;
            int? columns = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    return Invalid($"Interactive exec arguments contain duplicate property '{property.Name}'.");
                switch (property.Name)
                {
                    case "action":
                        if (property.Value.ValueKind != JsonValueKind.String)
                            return Invalid("Interactive exec argument 'action' must be a string.");
                        action = property.Value.GetString();
                        break;
                    case "command":
                        if (property.Value.ValueKind != JsonValueKind.String)
                            return Invalid("Interactive exec argument 'command' must be a string.");
                        command = property.Value.GetString();
                        break;
                    case "session_id":
                        if (property.Value.ValueKind != JsonValueKind.String
                            || !Guid.TryParse(property.Value.GetString(), out var parsedSessionId)
                            || parsedSessionId == Guid.Empty)
                            return Invalid("Interactive exec argument 'session_id' must be a nonempty UUID.");
                        sessionId = parsedSessionId;
                        break;
                    case "input":
                        if (property.Value.ValueKind != JsonValueKind.String)
                            return Invalid("Interactive exec argument 'input' must be a string.");
                        input = property.Value.GetString();
                        break;
                    case "offset":
                        if (property.Value.ValueKind != JsonValueKind.Number
                            || !property.Value.TryGetInt64(out var parsedOffset)
                            || parsedOffset is < 0 or > MaxSessionOutputBytes)
                            return Invalid($"Interactive exec argument 'offset' must be a whole number from 0 to {MaxSessionOutputBytes}.");
                        offset = parsedOffset;
                        break;
                    case "wait_seconds":
                        if (property.Value.ValueKind != JsonValueKind.Number
                            || !property.Value.TryGetInt32(out waitSeconds)
                            || waitSeconds is < 0 or > MaximumWaitSeconds)
                            return Invalid($"Interactive exec argument 'wait_seconds' must be a whole number from 0 to {MaximumWaitSeconds}.");
                        break;
                    case "rows":
                        if (!TryDimension(property.Value, out var parsedRows))
                            return Invalid($"Interactive exec argument 'rows' must be a whole number from {MinimumDimension} to {MaximumDimension}.");
                        rows = parsedRows;
                        break;
                    case "columns":
                        if (!TryDimension(property.Value, out var parsedColumns))
                            return Invalid($"Interactive exec argument 'columns' must be a whole number from {MinimumDimension} to {MaximumDimension}.");
                        columns = parsedColumns;
                        break;
                    default:
                        return Invalid($"Interactive exec arguments contain unsupported property '{Bound(property.Name)}'.");
                }
            }

            if (action is not ("start" or "interact" or "close"))
                return Invalid("Interactive exec argument 'action' must be 'start', 'interact', or 'close'.");
            if (command is not null
                && (string.IsNullOrWhiteSpace(command) || command.Length > ExecTool.MaxCommandLength))
                return Invalid($"Interactive exec argument 'command' must be nonblank and no longer than {ExecTool.MaxCommandLength} characters.");
            if (input is not null
                && (input.Length == 0 || Encoding.UTF8.GetByteCount(input) > MaxInputBytes))
                return Invalid($"Interactive exec argument 'input' must contain 1 to {MaxInputBytes} UTF-8 bytes.");

            if (action == "start")
            {
                if (command is null)
                    return Invalid("Interactive exec action 'start' requires 'command'.");
                if (sessionId is not null || input is not null || offset is not null)
                    return Invalid("Interactive exec action 'start' does not accept 'session_id', 'input', or 'offset'.");
            }
            else
            {
                if (sessionId is null || offset is null)
                    return Invalid($"Interactive exec action '{action}' requires 'session_id' and 'offset'.");
                if (command is not null)
                    return Invalid($"Interactive exec action '{action}' does not accept 'command'.");
            }

            if (action == "close" && (input is not null || rows is not null || columns is not null
                                      || seen.Contains("wait_seconds")))
                return Invalid("Interactive exec action 'close' does not accept 'input', 'rows', 'columns', or 'wait_seconds'.");

            arguments = new Arguments(
                action,
                command,
                sessionId,
                input,
                offset,
                waitSeconds,
                rows,
                columns);
            return true;
        }
        catch (JsonException)
        {
            return Invalid("Interactive exec arguments were not valid JSON.");
        }
        finally
        {
            error = parseError;
        }
    }

    internal static object ToProviderPayload(InteractiveResult result) => new
    {
        session_id = result.SessionId,
        status = result.Status,
        exit_code = result.ExitCode,
        output = result.Output,
        start_offset = result.StartOffset,
        next_offset = result.NextOffset,
        output_bytes = result.OutputBytes,
        has_more = result.HasMore,
        rows = result.Rows,
        columns = result.Columns,
        started_at = result.StartedAt,
        completed_at = result.CompletedAt,
        error = result.Error
    };

    private static bool TryDimension(JsonElement value, out int dimension)
    {
        dimension = 0;
        return value.ValueKind == JsonValueKind.Number
               && value.TryGetInt32(out dimension)
               && dimension is >= MinimumDimension and <= MaximumDimension;
    }

    private static string Bound(string value) =>
        value.Length <= 100 ? value : value[..100];

    internal sealed record Arguments(
        string Action,
        string? Command,
        Guid? SessionId,
        string? Input,
        long? Offset,
        int WaitSeconds,
        int? Rows,
        int? Columns);
}

internal sealed record InteractiveResult(
    Guid? SessionId,
    string Status,
    int? ExitCode,
    string Output,
    long StartOffset,
    long NextOffset,
    long OutputBytes,
    bool HasMore,
    int Rows,
    int Columns,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    string? Error);

internal sealed record InteractiveSessionSummary(
    Guid SessionId,
    Guid AgentId,
    Guid RunId,
    string Command,
    string Status,
    int? ExitCode,
    long OutputBytes,
    int Rows,
    int Columns,
    DateTime StartedAt,
    DateTime? CompletedAt,
    string? Error);
