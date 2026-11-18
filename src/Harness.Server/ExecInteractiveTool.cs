using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class ExecInteractiveTool
{
    internal const string Name = "exec_interactive";
    internal const int DefaultRows = 40;
    internal const int DefaultColumns = 120;
    internal const int MinimumDimension = 1;
    internal const int MaximumDimension = 500;
    internal const int DefaultWaitSeconds = 30;
    internal const int MaximumWaitSeconds = 30;
    internal const int MaxInputBytes = 16 * 1024;
    internal const int MaxInputHexCharacters = MaxInputBytes * 2;
    internal const int MaxResultOutputBytes = 32 * 1024;
    internal const int MaxSessionOutputBytes = 1024 * 1024;
    internal const int MaxTotalSessions = 32;
    // Named keys (the bytes an xterm sends). gemma4 (thinking off) wrote "^C", "Ctrl-C" or a literal "\x03" into input
    // for every key press and never used input_hex; with a key-name parameter it named the keys (tool tuning group 2,
    // review/tool-tuning-20261117/ledger.md: key requests 7/13 against 0/13).
    internal static readonly string[] KeyNames = ["ctrl-c", "ctrl-d", "enter", "tab", "escape", "up", "down", "left", "right"];
    internal static readonly IReadOnlyDictionary<string, byte[]> KeyBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
        ["ctrl-c"] = [0x03],
        ["ctrl-d"] = [0x04],
        ["enter"] = [0x0d],
        ["tab"] = [0x09],
        ["escape"] = [0x1b],
        ["up"] = [0x1b, 0x5b, 0x41],
        ["down"] = [0x1b, 0x5b, 0x42],
        ["left"] = [0x1b, 0x5b, 0x44],
        ["right"] = [0x1b, 0x5b, 0x43]
    };

    internal static readonly TimeSpan InputObservationQuietPeriod = TimeSpan.FromMilliseconds(250);
    internal static readonly TimeSpan MaxSessionLifetime = TimeSpan.FromHours(1);

    // Argument-name aliases (alias -> canonical top-level property) for the central argument
    // normalizer; this parser stays strict. 'session' was observed in production (2026-09-05)
    // and can only mean the session_id returned by start.
    internal static readonly IReadOnlyDictionary<string, string> ArgumentAliases =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["session"] = "session_id" };

    private static readonly string[] Properties =
        ["action", "command", "session_id", "input", "input_hex", "raw", "wait_seconds", "rows", "columns", "keys"];

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Control interactive CLIs/REPLs in a run-scoped PTY; exec is for one-shot commands. start: command, no " +
        "session_id. interact/close: returned session_id; omit only if one session exists.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    @enum = new[] { "start", "interact", "close" },
                    description = "start: run command; interact: send input and/or read new output (no input polls); close: end session."
                },
                command = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = ExecTool.MaxCommandLength,
                    description = "start only: Bash command; TERM=xterm-256color."
                },
                session_id = new
                {
                    type = "string",
                    format = "uuid",
                    description = "interact/close: ID returned by start in this run."
                },
                input = new
                {
                    type = "string",
                    minLength = 0,
                    maxLength = MaxInputBytes,
                    description = "UTF-8 text. Adds LF unless raw=true or input ends in LF/CR. Empty or omitted polls."
                },
                input_hex = new
                {
                    type = "string",
                    minLength = 2,
                    maxLength = MaxInputHexCharacters,
                    pattern = "^[0-9A-Fa-f]+$",
                    description = "Exact hex bytes for other keys/bytes; not with input, raw or keys."
                },
                raw = new
                {
                    type = "boolean",
                    @default = false,
                    description = "Send nonempty input without adding LF; input only."
                },
                wait_seconds = new
                {
                    type = "integer",
                    minimum = 0,
                    maximum = MaximumWaitSeconds,
                    @default = DefaultWaitSeconds,
                    description = "Output/state wait; 0 returns immediately."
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
                },
                keys = new
                {
                    type = "array",
                    items = new { type = "string", @enum = KeyNames },
                    description = "Keys pressed after input, in order; with keys, input gets no added LF."
                }
            },
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);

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
            string? inputHex = null;
            var raw = false;
            List<string>? keys = null;
            var waitSeconds = DefaultWaitSeconds;
            int? rows = null;
            int? columns = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    return Invalid($"Interactive exec arguments contain duplicate property '{Bound(property.Name)}'.");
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
                    case "input_hex":
                        if (property.Value.ValueKind != JsonValueKind.String)
                            return Invalid("Interactive exec argument 'input_hex' must be a string.");
                        inputHex = property.Value.GetString();
                        break;
                    case "raw":
                        if (property.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                            return Invalid("Interactive exec argument 'raw' must be a boolean.");
                        raw = property.Value.GetBoolean();
                        break;
                    case "keys":
                        if (property.Value.ValueKind != JsonValueKind.Array)
                            return Invalid("Interactive exec argument 'keys' must be an array of key names.");
                        keys = [];
                        foreach (var item in property.Value.EnumerateArray())
                        {
                            if (item.ValueKind != JsonValueKind.String || !KeyBytes.ContainsKey(item.GetString()!))
                                return Invalid($"Interactive exec argument 'keys' takes only these names: {string.Join(", ", KeyNames)}.");
                            keys.Add(item.GetString()!);
                        }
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
                        return Invalid(FileTools.UnsupportedPropertyError("Interactive exec", property.Name, Properties));
                }
            }

            if (action is not ("start" or "interact" or "close"))
                return Invalid("Interactive exec argument 'action' must be 'start' (run command in a new PTY), " +
                               "'interact' (send input and/or read new output; omit input to poll), or 'close' " +
                               "(end the session).");
            if (command is not null
                && (string.IsNullOrWhiteSpace(command) || !TextBounds.IsPersistable(command)
                    || command.Length > ExecTool.MaxCommandLength))
                return Invalid($"Interactive exec argument 'command' must be nonblank, contain valid text without NUL, and be no longer than {ExecTool.MaxCommandLength} characters.");
            if (input is not null)
            {
                var appendedBytes = !raw && input.Length > 0 && input[^1] is not ('\n' or '\r') ? 1 : 0;
                if (Encoding.UTF8.GetByteCount(input) + appendedBytes > MaxInputBytes)
                    return Invalid($"Interactive exec argument 'input' must contain at most {MaxInputBytes} UTF-8 bytes after line submission.");
            }
            if (inputHex is not null
                && (inputHex.Length is 0 or > MaxInputHexCharacters
                    || inputHex.Length % 2 != 0
                    || !inputHex.All(IsHexCharacter)))
                return Invalid($"Interactive exec argument 'input_hex' must contain 1 to {MaxInputBytes} bytes as hexadecimal pairs.");
            if (seen.Contains("input") && seen.Contains("input_hex"))
                return Invalid("Interactive exec arguments 'input' and 'input_hex' are mutually exclusive.");
            if (seen.Contains("raw") && seen.Contains("input_hex"))
                return Invalid("Interactive exec arguments 'raw' and 'input_hex' are mutually exclusive.");
            if (seen.Contains("keys") && seen.Contains("input_hex"))
                return Invalid("Interactive exec arguments 'keys' and 'input_hex' are mutually exclusive; put every byte in input_hex.");

            if (action == "start")
            {
                if (command is null)
                    return Invalid("Interactive exec action 'start' requires 'command'.");
                if (sessionId is not null || seen.Contains("input") || seen.Contains("input_hex")
                                          || seen.Contains("raw") || seen.Contains("keys"))
                    return Invalid("Interactive exec action 'start' does not accept 'session_id', 'input', 'input_hex', 'raw', or 'keys'.");
            }
            else
            {
                if (command is not null)
                    return Invalid($"Interactive exec action '{action}' does not accept 'command'.");
            }

            if (action == "close" && (seen.Contains("input") || seen.Contains("input_hex")
                                      || seen.Contains("raw") || seen.Contains("keys")
                                      || rows is not null || columns is not null
                                      || seen.Contains("wait_seconds")))
                return Invalid("Interactive exec action 'close' does not accept 'input', 'input_hex', 'raw', 'keys', 'rows', 'columns', or 'wait_seconds'.");

            if (seen.Contains("raw") && string.IsNullOrEmpty(input))
                return Invalid("Interactive exec argument 'raw' requires nonempty 'input'; omit 'raw' when polling.");

            if (input?.Length == 0) input = null;

            // Keys follow the input text as exact bytes (no added LF), so the runtimes and the node protocol see one
            // input_hex payload. An empty array presses nothing.
            if (keys is { Count: > 0 })
            {
                var bytes = new List<byte>(input is null ? [] : Encoding.UTF8.GetBytes(input));
                foreach (var key in keys) bytes.AddRange(KeyBytes[key]);
                if (bytes.Count > MaxInputBytes)
                    return Invalid($"Interactive exec arguments 'input' and 'keys' must contain at most {MaxInputBytes} bytes together.");
                inputHex = Convert.ToHexString(bytes.ToArray());
                input = null;
                raw = false;
            }

            arguments = new Arguments(
                action,
                command,
                sessionId,
                input,
                inputHex,
                raw,
                waitSeconds,
                rows,
                columns);
            return true;
        }
        catch (JsonException exception)
        {
            return Invalid($"Interactive exec arguments were not valid JSON ({FileTools.JsonFailureReason(exception)}). " +
                           "Send one JSON object and escape quotes, backslashes and newlines inside strings.");
        }
        catch (InvalidOperationException)
        {
            return Invalid("Interactive exec arguments must contain valid Unicode.");
        }
        finally
        {
            error = parseError;
        }
    }

    // A session exchanges many short results. Each carries its own output and state; the terminal size and start time
    // are the session's, so they are stated when it starts or is resized (describeTerminal), and nulls are left out.
    internal static JsonObject ToProviderPayload(InteractiveResult result, bool describeTerminal = true)
    {
        var payload = new JsonObject { ["session_id"] = result.SessionId, ["status"] = result.Status };
        if (result.ExitCode is { } exitCode) payload["exit_code"] = exitCode;
        payload["output"] = result.Output;
        payload["output_bytes"] = result.OutputBytes;
        payload["has_more"] = result.HasMore;
        if (describeTerminal)
        {
            payload["rows"] = result.Rows;
            payload["columns"] = result.Columns;
            if (result.StartedAt is { } started) payload["started_at"] = started;
        }
        if (result.CompletedAt is { } completed) payload["completed_at"] = completed;
        if (result.Error is not null) payload["error"] = result.Error;
        return payload;
    }

    private static bool TryDimension(JsonElement value, out int dimension)
    {
        dimension = 0;
        return value.ValueKind == JsonValueKind.Number
               && value.TryGetInt32(out dimension)
               && dimension is >= MinimumDimension and <= MaximumDimension;
    }

    private static bool IsHexCharacter(char value) =>
        value is >= '0' and <= '9' or >= 'A' and <= 'F' or >= 'a' and <= 'f';

    private static string Bound(string value) =>
        TextBounds.BoundDiagnostic(value, 100);

    internal sealed record Arguments(
        string Action,
        string? Command,
        Guid? SessionId,
        string? Input,
        string? InputHex,
        bool Raw,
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
    string? Error,
    string? Retention = null,
    string? NodeLabel = null);
