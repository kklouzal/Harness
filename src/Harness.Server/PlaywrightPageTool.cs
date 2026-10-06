using System.Text.Json;
using System.Text.RegularExpressions;

internal static partial class PlaywrightPageTool
{
    internal const string Name = "playwright_page";
    internal const int MaxUrlLength = 4_096;
    internal const int MaxTargetLength = 1_024;
    internal const int MaxTextLength = 16_384;
    internal const int MaxCodeLength = 16_384;
    internal const int MaxKeyLength = 128;
    internal const int MaxPatternLength = 4_096;
    internal const int MaxSessionLength = 32;
    internal const int DefaultIdleMinutes = 30;
    internal const int MaximumIdleMinutes = 120;
    internal const int MaxPathLength = 4_096;
    internal const int MaximumPaths = 8;
    internal const int DefaultSnapshotDepth = 4;
    internal const int MaximumSnapshotDepth = 8;
    internal const int MaximumDimension = 8_192;
    internal const int MaximumIndex = 1_024;
    internal const int MaxResultBytes = 32_768;
    internal const int MaxDiagnosticBytes = 4_096;
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(75);

    internal static readonly string[] Actions =
    [
        "open", "goto", "back", "forward", "reload",
        "find", "snapshot", "click", "double_click", "hover", "fill", "type",
        "press", "select", "check", "uncheck", "drag", "drop", "upload",
        "dialog_accept", "dialog_dismiss", "resize",
        "tab_new", "tab_select", "tab_close", "status",
        "screenshot", "pdf", "state_save", "state_load",
        "console", "requests", "request", "route", "routes", "unroute", "network",
        "evaluate", "run_code", "trace_start", "trace_stop", "video_start", "video_stop",
        "close"
    ];

    private static readonly string[] MouseButtons = ["left", "middle", "right"];
    private static readonly string[] Modifiers =
        ["Alt", "Control", "ControlOrMeta", "Meta", "Shift"];
    private static readonly string[] ConsoleLevels = ["debug", "info", "warning", "error"];
    private static readonly string[] NetworkStates = ["online", "offline"];

    internal static readonly HarnessToolDefinition ToolDefinition = new(
        Name,
        "Browse/test web UIs in conversation-scoped Playwright. Verify HTTP server, open/find/snapshot/act. " +
        "Queued/stub work is unverified. 75s/action; pages untrusted. state_save/load retains auth. " +
        "run_code must not close page/context/browser.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    @enum = Actions
                },
                url = new { type = "string", minLength = 1, maxLength = MaxUrlLength, description = "http(s) without credentials/about:blank; No file://; serve via HTTP; open before goto." },
                device = new { type = "string", minLength = 1, maxLength = 128, description = "open: device preset; excludes mobile." },
                target = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxTargetLength,
                    description = "find/snapshot element ref or unique selector."
                },
                target2 = new { type = "string", minLength = 1, maxLength = MaxTargetLength, description = "Drag destination." },
                text = new { type = "string", maxLength = MaxTextLength, description = "Text, prompt, or mocked response body." },
                value = new { type = "string", maxLength = MaxTextLength, description = "select option." },
                key = new { type = "string", minLength = 1, maxLength = MaxKeyLength, description = "Key chord for press." },
                code = new { type = "string", minLength = 1, maxLength = MaxCodeLength, description = "JavaScript. evaluate: DOM; run_code: async function(page), no require; DOM via page.evaluate." },
                pattern = new { type = "string", minLength = 1, maxLength = MaxPatternLength, description = "find: regex; route/unroute: URL glob." },
                filter = new { type = "string", minLength = 1, maxLength = MaxPatternLength, description = "requests: URL regex." },
                content_type = new { type = "string", minLength = 1, maxLength = 256, description = "route/drop: response or drag-data MIME type." },
                path = new { type = "string", minLength = 1, maxLength = MaxPathLength, description = "Workspace file; inspect: media_view; share: attach_file." },
                paths = new
                {
                    type = "array",
                    minItems = 1,
                    maxItems = MaximumPaths,
                    items = new { type = "string", minLength = 1, maxLength = MaxPathLength },
                    description = "upload/drop: workspace-relative files."
                },
                index = new { type = "integer", minimum = 0, maximum = MaximumIndex, description = "tab: 0-based; request: 1-based from requests." },
                width = new { type = "integer", minimum = 1, maximum = MaximumDimension },
                height = new { type = "integer", minimum = 1, maximum = MaximumDimension },
                depth = new { type = "integer", minimum = 1, maximum = MaximumSnapshotDepth, @default = DefaultSnapshotDepth },
                status_code = new { type = "integer", minimum = 100, maximum = 599, description = "route: status (default 200)." },
                button = new { type = "string", @enum = MouseButtons },
                modifiers = new
                {
                    type = "array",
                    maxItems = Modifiers.Length,
                    uniqueItems = true,
                    items = new { type = "string", @enum = Modifiers }
                },
                level = new { type = "string", @enum = ConsoleLevels, description = "console: minimum severity (info default)." },
                state = new { type = "string", @enum = NetworkStates },
                mobile = new { type = "boolean", @default = false, description = "open: generic mobile emulation." },
                idle_minutes = new { type = "integer", minimum = 1, maximum = MaximumIdleMinutes, @default = DefaultIdleMinutes, description = "open/state_load; omission retains lifetime." },
                submit = new { type = "boolean", @default = false, description = "fill/type: submit text." },
                full_page = new { type = "boolean", @default = false, description = "screenshot: whole page." },
                high_resolution = new { type = "boolean", @default = false, description = "screenshot: high resolution." },
                boxes = new { type = "boolean", @default = false, description = "snapshot: element boxes." },
                include_static = new { type = "boolean", @default = false, description = "requests: static resources." },
                clear = new { type = "boolean", @default = false, description = "console/requests: clear log." },
                session = new
                {
                    type = "string",
                    minLength = 1,
                    maxLength = MaxSessionLength,
                    pattern = "^[A-Za-z0-9][A-Za-z0-9_-]*$",
                    description = "Conversation-local browser alias, not a PTY UUID."
                }
            },
            required = new[] { "action" },
            additionalProperties = false
        }));

    internal sealed record Arguments(
        string Action,
        string? Url = null,
        string? Target = null,
        string? Target2 = null,
        string? Text = null,
        string? Value = null,
        string? Key = null,
        string? Code = null,
        string? Pattern = null,
        string? Filter = null,
        string? ContentType = null,
        string? Path = null,
        string[]? Paths = null,
        int? Index = null,
        int? Width = null,
        int? Height = null,
        int Depth = DefaultSnapshotDepth,
        int? StatusCode = null,
        string? Button = null,
        string[]? Modifiers = null,
        string? Level = null,
        string? State = null,
        bool Submit = false,
        bool FullPage = false,
        bool HighResolution = false,
        bool Boxes = false,
        bool IncludeStatic = false,
        bool Clear = false,
        string? Device = null,
        bool Mobile = false,
        string? Session = null,
        int? IdleMinutes = null);

    internal static bool TryParseArguments(
        string argumentsJson,
        out Arguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        Arguments? parsedArguments = null;
        string? parsedError = null;
        try
        {
            using var document = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 5
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Fail("playwright_page arguments must be a JSON object.");

            var actionForFieldErrors = SupportedActionForErrors(document.RootElement);

            string? action = null;
            string? url = null;
            string? device = null;
            string? target = null;
            string? target2 = null;
            string? text = null;
            string? value = null;
            string? key = null;
            string? code = null;
            string? pattern = null;
            string? filter = null;
            string? contentType = null;
            string? path = null;
            string[]? paths = null;
            int? index = null;
            int? width = null;
            int? height = null;
            var depth = DefaultSnapshotDepth;
            int? statusCode = null;
            string? button = null;
            string[]? modifiers = null;
            string? level = null;
            string? state = null;
            var submit = false;
            var fullPage = false;
            var highResolution = false;
            var boxes = false;
            var includeStatic = false;
            var clear = false;
            var mobile = false;
            string? session = null;
            int? idleMinutes = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    return Fail($"playwright_page arguments contain duplicate property '{property.Name}'.");
                switch (property.Name)
                {
                    case "action":
                        if (!TryString(property.Value, MaxKeyLength, false, out action))
                            return Fail("playwright_page argument 'action' must be a nonblank string.");
                        break;
                    case "url":
                        if (!TryString(property.Value, MaxUrlLength, false, out url))
                            return Fail($"playwright_page argument 'url' must be a nonblank string of at most {MaxUrlLength} characters.");
                        break;
                    case "device":
                        if (!TryString(property.Value, 128, false, out device))
                            return Fail("playwright_page argument 'device' must be a nonblank string of at most 128 characters.");
                        break;
                    case "target":
                        if (!TryString(property.Value, MaxTargetLength, false, out target))
                            return Fail($"playwright_page argument 'target' must be a nonblank string of at most {MaxTargetLength} characters.");
                        break;
                    case "target2":
                        if (!TryString(property.Value, MaxTargetLength, false, out target2))
                            return Fail($"playwright_page argument 'target2' must be a nonblank string of at most {MaxTargetLength} characters.");
                        break;
                    case "text":
                        if (!TryString(property.Value, MaxTextLength, true, out text))
                            return Fail($"playwright_page argument 'text' must be a string of at most {MaxTextLength} characters.");
                        break;
                    case "value":
                        if (!TryString(property.Value, MaxTextLength, true, out value))
                            return Fail($"playwright_page argument 'value' must be a string of at most {MaxTextLength} characters.");
                        break;
                    case "key":
                        if (!TryString(property.Value, MaxKeyLength, false, out key))
                            return Fail($"playwright_page argument 'key' must be a nonblank string of at most {MaxKeyLength} characters.");
                        break;
                    case "code":
                        if (!TryString(property.Value, MaxCodeLength, false, out code))
                            return Fail($"playwright_page argument 'code' must be a nonblank string of at most {MaxCodeLength} characters.");
                        break;
                    case "pattern":
                        if (!TryString(property.Value, MaxPatternLength, false, out pattern))
                            return Fail($"playwright_page argument 'pattern' must be a nonblank string of at most {MaxPatternLength} characters.");
                        break;
                    case "filter":
                        if (!TryString(property.Value, MaxPatternLength, false, out filter))
                            return Fail($"playwright_page argument 'filter' must be a nonblank string of at most {MaxPatternLength} characters.");
                        break;
                    case "content_type":
                        if (!TryString(property.Value, 256, false, out contentType))
                            return Fail("playwright_page argument 'content_type' must be a nonblank string of at most 256 characters.");
                        break;
                    case "path":
                        if (!TryString(property.Value, MaxPathLength, false, out path))
                            return Fail($"playwright_page argument 'path' must be a nonblank string of at most {MaxPathLength} characters.");
                        break;
                    case "paths":
                        if (!TryStringArray(property.Value, MaxPathLength, MaximumPaths, out paths))
                            return Fail($"playwright_page argument 'paths' must contain 1 to {MaximumPaths} nonblank path strings.");
                        break;
                    case "index":
                        if (!TryInteger(property.Value, 0, MaximumIndex, out index))
                            return Fail($"playwright_page argument 'index' must be an integer from 0 to {MaximumIndex}.");
                        break;
                    case "width":
                        if (!TryInteger(property.Value, 1, MaximumDimension, out width))
                            return Fail($"playwright_page argument 'width' must be an integer from 1 to {MaximumDimension}.");
                        break;
                    case "height":
                        if (!TryInteger(property.Value, 1, MaximumDimension, out height))
                            return Fail($"playwright_page argument 'height' must be an integer from 1 to {MaximumDimension}.");
                        break;
                    case "depth":
                        if (!TryInteger(property.Value, 1, MaximumSnapshotDepth, out var parsedDepth))
                            return Fail($"playwright_page argument 'depth' must be an integer from 1 to {MaximumSnapshotDepth}.");
                        depth = parsedDepth!.Value;
                        break;
                    case "status_code":
                        if (!TryInteger(property.Value, 100, 599, out statusCode))
                            return Fail("playwright_page argument 'status_code' must be an integer from 100 to 599.");
                        break;
                    case "button":
                        if (!TryEnum(property.Value, MouseButtons, out button))
                            return Fail("playwright_page argument 'button' must be left, middle, or right.");
                        break;
                    case "modifiers":
                        if (!TryEnumArray(property.Value, Modifiers, out modifiers))
                            return Fail("playwright_page argument 'modifiers' contains an unsupported or duplicate modifier.");
                        break;
                    case "level":
                        if (!TryEnum(property.Value, ConsoleLevels, out level))
                            return Fail("playwright_page argument 'level' must be debug, info, warning, or error.");
                        break;
                    case "state":
                        if (!TryEnum(property.Value, NetworkStates, out state))
                            return Fail("playwright_page argument 'state' must be online or offline.");
                        break;
                    case "mobile":
                        if (!TryBoolean(property.Value, out mobile))
                            return Fail("playwright_page argument 'mobile' must be a boolean.");
                        break;
                    case "submit":
                        if (!TryBoolean(property.Value, out submit))
                            return Fail("playwright_page argument 'submit' must be a boolean.");
                        break;
                    case "full_page":
                        if (!TryBoolean(property.Value, out fullPage))
                            return Fail("playwright_page argument 'full_page' must be a boolean.");
                        break;
                    case "high_resolution":
                        if (!TryBoolean(property.Value, out highResolution))
                            return Fail("playwright_page argument 'high_resolution' must be a boolean.");
                        break;
                    case "boxes":
                        if (!TryBoolean(property.Value, out boxes))
                            return Fail("playwright_page argument 'boxes' must be a boolean.");
                        break;
                    case "include_static":
                        if (!TryBoolean(property.Value, out includeStatic))
                            return Fail("playwright_page argument 'include_static' must be a boolean.");
                        break;
                    case "clear":
                        if (!TryBoolean(property.Value, out clear))
                            return Fail("playwright_page argument 'clear' must be a boolean.");
                        break;
                    case "idle_minutes":
                        if (property.Value.ValueKind != JsonValueKind.Number
                            || !property.Value.TryGetInt32(out var minutes)
                            || minutes < 1 || minutes > MaximumIdleMinutes)
                            return Fail($"playwright_page argument 'idle_minutes' must be an integer from 1 to {MaximumIdleMinutes}.");
                        idleMinutes = minutes;
                        break;
                    case "session":
                        if (!TryString(property.Value, MaxSessionLength, false, out session)
                            || !SessionPattern().IsMatch(session!))
                            return Fail("playwright_page argument 'session' must start with an ASCII letter or digit and contain only letters, digits, '_' or '-'.");
                        break;
                    default:
                        if (actionForFieldErrors is not null)
                        {
                            var accepted = AllowedFields(actionForFieldErrors);
                            return Fail(
                                $"playwright_page action '{actionForFieldErrors}' does not accept '{Bound(property.Name)}'. " +
                                $"Accepted fields: {string.Join(", ", accepted.Order(StringComparer.Ordinal))}.");
                        }
                        return Fail($"playwright_page arguments contain unsupported property '{Bound(property.Name)}'.");
                }
            }

            if (action is null || !Actions.Contains(action, StringComparer.Ordinal))
                return Fail("playwright_page requires a supported 'action'.");
            if (url is not null && !ValidUrl(url))
                return Fail("playwright_page 'url' must be an absolute http(s) URL or about:blank, without embedded credentials.");
            if (path is not null && !ValidWorkspacePath(path))
                return Fail("playwright_page 'path' must be workspace-relative without empty, '.' or '..' segments.");
            if (paths is not null && paths.Any(candidate => !ValidWorkspacePath(candidate)))
                return Fail("playwright_page upload 'paths' must be workspace-relative without empty, '.' or '..' segments.");
            if (path is not null && !ValidActionPath(action, path))
                return Fail($"playwright_page action '{action}' does not accept the file extension in 'path'.");

            var allowed = AllowedFields(action);
            var irrelevant = seen.FirstOrDefault(name => !allowed.Contains(name));
            if (irrelevant is not null)
                return Fail(
                    $"playwright_page action '{action}' does not accept '{irrelevant}'. " +
                    $"Accepted fields: {string.Join(", ", allowed.Order(StringComparer.Ordinal))}.");

            if (action == "goto" && url is null) return Required("goto", "url");
            if (action == "find" && ((text is null) == (pattern is null)
                                     || text is not null && string.IsNullOrWhiteSpace(text)))
                return Fail("playwright_page action 'find' requires exactly one of 'text' or 'pattern'.");
            if (action is "click" or "double_click" or "hover" or "fill" or "select"
                or "check" or "uncheck" or "drag" or "drop" && target is null)
                return Required(action, "target");
            if (action == "drag" && target2 is null) return Required("drag", "target2");
            if (action == "drop" && paths is null && !seen.Contains("text"))
                return Fail("playwright_page action 'drop' requires 'paths' and/or 'text'.");
            if (action == "drop" && contentType is not null && !seen.Contains("text"))
                return Fail("playwright_page action 'drop' accepts 'content_type' only with 'text'.");
            if (action == "fill" && !seen.Contains("text"))
                return Fail("playwright_page action 'fill' requires 'text'; an empty string clears the field.");
            if (action == "type" && !seen.Contains("text")) return Required("type", "text");
            if (action == "press" && key is null) return Required("press", "key");
            if (action == "select" && !seen.Contains("value")) return Required("select", "value");
            if (action == "upload" && paths is null) return Required("upload", "paths");
            if (action == "resize" && (width is null || height is null))
                return Fail("playwright_page action 'resize' requires 'width' and 'height'.");
            if (action == "tab_select" && index is null) return Required("tab_select", "index");
            if (action == "state_save" && path is null) return Required("state_save", "path");
            if (action == "state_load" && path is null) return Required("state_load", "path");
            if (action == "request" && (index is null || index == 0))
                return Fail("playwright_page action 'request' requires 1-based 'index'.");
            if (action == "route" && pattern is null) return Required("route", "pattern");
            if (action == "network" && state is null) return Required("network", "state");
            if (action is "evaluate" or "run_code" && code is null) return Required(action, "code");
            if (action == "video_start" && (width is null) != (height is null))
                return Fail("playwright_page action 'video_start' requires both 'width' and 'height' when either is supplied.");
            if (action == "open" && device is not null && mobile)
                return Fail("playwright_page action 'open' accepts either 'device' or 'mobile', not both.");

            parsedArguments = new Arguments(
                action, url, target, target2, text, value, key, code, pattern, filter,
                contentType, path, paths, index, width, height, depth, statusCode, button,
                modifiers, level, state, submit, fullPage, highResolution, boxes,
                includeStatic, clear, device, mobile, session, idleMinutes);
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return Fail("playwright_page arguments were not valid JSON.");
        }
        finally
        {
            arguments = parsedArguments;
            error = parsedError;
        }

        bool Required(string requiredAction, string field) =>
            Fail($"playwright_page action '{requiredAction}' requires '{field}'.");

        bool Fail(string message)
        {
            parsedArguments = null;
            parsedError = message;
            return false;
        }
    }

    private static string? SupportedActionForErrors(JsonElement root)
    {
        var properties = root.EnumerateObject()
            .Where(property => property.Name == "action")
            .ToArray();
        return properties.Length == 1
               && TryString(properties[0].Value, MaxKeyLength, false, out var action)
               && Actions.Contains(action, StringComparer.Ordinal)
            ? action
            : null;
    }

    private static HashSet<string> AllowedFields(string action)
    {
        HashSet<string> Fields(params string[] names) =>
            ["action", "session", .. names];

        return action switch
        {
            "open" => Fields("url", "device", "mobile", "idle_minutes"),
            "tab_new" => Fields("url"),
            "goto" => Fields("url"),
            "back" or "forward" or "reload" or "dialog_dismiss" or "status"
                or "routes" or "trace_start" or "trace_stop" or "video_stop" or "close" => Fields(),
            "find" => Fields("text", "pattern"),
            "snapshot" => Fields("target", "depth", "boxes", "path"),
            "click" or "double_click" => Fields("target", "button", "modifiers"),
            "hover" or "check" or "uncheck" => Fields("target"),
            "fill" => Fields("target", "text", "submit"),
            "type" => Fields("text", "submit"),
            "press" => Fields("key"),
            "select" => Fields("target", "value"),
            "drag" => Fields("target", "target2"),
            "drop" => Fields("target", "paths", "text", "content_type"),
            "upload" => Fields("paths"),
            "dialog_accept" => Fields("text"),
            "resize" => Fields("width", "height"),
            "tab_select" or "tab_close" => Fields("index"),
            "screenshot" => Fields("target", "path", "full_page", "high_resolution"),
            "pdf" or "state_save" => Fields("path"),
            "state_load" => Fields("path", "idle_minutes"),
            "console" => Fields("level", "clear"),
            "requests" => Fields("filter", "include_static", "clear"),
            "request" => Fields("index", "path"),
            "route" => Fields("pattern", "status_code", "text", "content_type"),
            "unroute" => Fields("pattern"),
            "network" => Fields("state"),
            "evaluate" => Fields("code", "target", "path"),
            "run_code" => Fields("code"),
            "video_start" => Fields("path", "width", "height"),
            _ => throw new InvalidOperationException("Unsupported Playwright action.")
        };
    }

    internal static IReadOnlyList<string> CliArguments(
        Arguments arguments,
        Guid conversationId,
        string workspace)
    {
        if (conversationId == Guid.Empty)
            throw new ArgumentException("Conversation ID is required.", nameof(conversationId));
        if (!Path.IsPathFullyQualified(workspace))
            throw new ArgumentException("Workspace must be an absolute path.", nameof(workspace));
        var values = new List<string>
        {
            "--json",
            $"-s={RuntimeSession(arguments, conversationId)}",
            arguments.Action switch
            {
                "back" => "go-back",
                "forward" => "go-forward",
                "double_click" => "dblclick",
                "dialog_accept" => "dialog-accept",
                "dialog_dismiss" => "dialog-dismiss",
                "tab_new" => "tab-new",
                "tab_select" => "tab-select",
                "tab_close" => "tab-close",
                "status" => "tab-list",
                "state_save" => "state-save",
                "state_load" => "state-load",
                "routes" => "route-list",
                "network" => "network-state-set",
                "evaluate" => "eval",
                "run_code" => "run-code",
                "trace_start" => "tracing-start",
                "trace_stop" => "tracing-stop",
                "video_start" => "video-start",
                "video_stop" => "video-stop",
                _ => arguments.Action
            }
        };
        switch (arguments.Action)
        {
            case "snapshot":
                values.Add($"--depth={arguments.Depth}");
                if (arguments.Boxes) values.Add("--boxes");
                AddFilename();
                AddPositionals(arguments.Target);
                break;
            case "find":
                if (arguments.Pattern is not null) values.Add($"--regex={arguments.Pattern}");
                else AddPositionals(arguments.Text);
                break;
            case "click" or "double_click":
                if (arguments.Modifiers is not null)
                    foreach (var modifier in arguments.Modifiers)
                        values.Add($"--modifiers={modifier}");
                AddPositionals(arguments.Target, arguments.Button);
                break;
            case "fill":
                if (arguments.Submit) values.Add("--submit");
                AddPositionals(arguments.Target, arguments.Text);
                break;
            case "type":
                if (arguments.Submit) values.Add("--submit");
                AddPositionals(arguments.Text);
                break;
            case "screenshot":
                AddFilename();
                if (arguments.FullPage) values.Add("--full-page");
                if (arguments.HighResolution) values.Add("--hires");
                AddPositionals(arguments.Target);
                break;
            case "pdf":
                AddFilename();
                break;
            case "requests":
                if (arguments.IncludeStatic) values.Add("--static");
                if (arguments.Filter is not null) values.Add($"--filter={arguments.Filter}");
                if (arguments.Clear) values.Add("--clear");
                break;
            case "request":
                AddFilename();
                AddPositionals(arguments.Index?.ToString());
                break;
            case "console":
                if (arguments.Clear) values.Add("--clear");
                AddPositionals(arguments.Level);
                break;
            case "route":
                if (arguments.StatusCode is not null) values.Add($"--status={arguments.StatusCode}");
                if (arguments.Text is not null) values.Add($"--body={arguments.Text}");
                if (arguments.ContentType is not null) values.Add($"--content-type={arguments.ContentType}");
                AddPositionals(arguments.Pattern);
                break;
            case "evaluate":
                AddFilename();
                AddPositionals(arguments.Code, arguments.Target);
                break;
            case "video_start":
                if (arguments.Width is not null)
                    values.Add($"--size={arguments.Width}x{arguments.Height}");
                AddPositionals(arguments.Path);
                break;
            case "upload":
                AddPositionals(arguments.Paths!.Select(AbsoluteWorkspacePath).ToArray());
                break;
            case "drop":
                if (arguments.Paths is not null)
                    foreach (var path in arguments.Paths)
                        values.Add($"--path={AbsoluteWorkspacePath(path)}");
                if (arguments.Text is not null)
                    values.Add($"--data={arguments.ContentType ?? "text/plain"}={arguments.Text}");
                AddPositionals(arguments.Target);
                break;
            case "open":
                if (arguments.Device is not null) values.Add($"--device={arguments.Device}");
                if (arguments.Mobile) values.Add("--mobile");
                AddPositionals(arguments.Url);
                break;
            case "goto" or "tab_new":
                AddPositionals(arguments.Url);
                break;
            case "hover" or "check" or "uncheck":
                AddPositionals(arguments.Target);
                break;
            case "press":
                AddPositionals(arguments.Key);
                break;
            case "select":
                AddPositionals(arguments.Target, arguments.Value);
                break;
            case "drag":
                AddPositionals(arguments.Target, arguments.Target2);
                break;
            case "dialog_accept":
                AddPositionals(arguments.Text);
                break;
            case "resize":
                AddPositionals(arguments.Width?.ToString(), arguments.Height?.ToString());
                break;
            case "tab_select" or "tab_close":
                AddPositionals(arguments.Index?.ToString());
                break;
            case "state_save" or "state_load":
                AddPositionals(arguments.Path);
                break;
            case "unroute":
                AddPositionals(arguments.Pattern);
                break;
            case "network":
                AddPositionals(arguments.State);
                break;
            case "run_code":
                AddPositionals(arguments.Code);
                break;
        }
        return values;

        void AddFilename()
        {
            if (arguments.Path is not null) values.Add($"--filename={arguments.Path}");
        }

        void AddPositionals(params string?[] positionals)
        {
            var present = positionals.Where(candidate => candidate is not null).ToArray();
            if (present.Length == 0) return;
            values.Add("--");
            values.AddRange(present!);
        }

        string AbsoluteWorkspacePath(string relativePath) =>
            Path.Combine(workspace, relativePath.Replace('/', Path.DirectorySeparatorChar));
    }

    internal static Dictionary<string, object?> ToValidationPayload(Arguments arguments)
    {
        var payload = new Dictionary<string, object?> { ["action"] = arguments.Action };
        Add("url", arguments.Url);
        Add("target", arguments.Target);
        Add("target2", arguments.Target2);
        Add("text", arguments.Text);
        Add("value", arguments.Value);
        Add("key", arguments.Key);
        Add("code", arguments.Code);
        Add("pattern", arguments.Pattern);
        Add("filter", arguments.Filter);
        Add("content_type", arguments.ContentType);
        Add("path", arguments.Path);
        Add("paths", arguments.Paths);
        Add("index", arguments.Index);
        Add("width", arguments.Width);
        Add("height", arguments.Height);
        if (arguments.Depth != DefaultSnapshotDepth) payload["depth"] = arguments.Depth;
        Add("status_code", arguments.StatusCode);
        Add("button", arguments.Button);
        Add("modifiers", arguments.Modifiers);
        Add("level", arguments.Level);
        Add("state", arguments.State);
        if (arguments.Submit) payload["submit"] = true;
        if (arguments.FullPage) payload["full_page"] = true;
        if (arguments.HighResolution) payload["high_resolution"] = true;
        if (arguments.Boxes) payload["boxes"] = true;
        if (arguments.IncludeStatic) payload["include_static"] = true;
        if (arguments.Clear) payload["clear"] = true;
        Add("device", arguments.Device);
        if (arguments.Mobile) payload["mobile"] = true;
        Add("session", arguments.Session);
        Add("idle_minutes", arguments.IdleMinutes);
        return payload;

        void Add(string name, object? value)
        {
            if (value is not null) payload[name] = value;
        }
    }

    internal static bool Equivalent(Arguments left, Arguments right) =>
        JsonSerializer.Serialize(ToValidationPayload(left))
        == JsonSerializer.Serialize(ToValidationPayload(right));

    internal static bool IsOutputPathAction(string action) =>
        action is "snapshot" or "screenshot" or "pdf" or "state_save" or "request"
            or "evaluate" or "video_start";

    internal static string SessionLabel(Arguments arguments) => arguments.Session ?? "default";

    internal static object ToProviderPayload(PlaywrightPageResult result)
    {
        var payload = new Dictionary<string, object?>
        {
            ["status"] = result.Status,
            ["action"] = result.Action,
            ["session"] = result.Session,
            ["result"] = result.Result,
            ["error"] = result.Error
        };
        if (result.Status == "succeeded" && result.Action is "screenshot" or "video_stop")
            payload["guidance"] = "Artifact captured; its pixels have not been supplied to you. For visual inspection, call media_view with the returned workspace path; do not encode media into text.";
        else if (result.Status != "succeeded" && result.Action is "run_code" or "evaluate")
            payload["guidance"] = "Earlier page changes or artifact writes may have completed; failure does not roll them back. Inspect current state before repeating mutations.";
        return payload;
    }

    internal static string RuntimeSession(Arguments arguments, Guid conversationId) =>
        $"conversation-{conversationId:N}" +
        (arguments.Session is null ? "" : $"-{arguments.Session}");

    private static bool TryString(
        JsonElement value,
        int maximumLength,
        bool allowEmpty,
        out string? parsed)
    {
        parsed = null;
        if (value.ValueKind != JsonValueKind.String) return false;
        parsed = value.GetString();
        return parsed is not null
               && parsed.Length <= maximumLength
               && !parsed.Contains('\0')
               && (allowEmpty || !string.IsNullOrWhiteSpace(parsed));
    }

    private static bool TryStringArray(
        JsonElement value,
        int maximumLength,
        int maximumItems,
        out string[]? parsed)
    {
        parsed = null;
        if (value.ValueKind != JsonValueKind.Array) return false;
        var items = value.EnumerateArray().ToArray();
        if (items.Length is 0 || items.Length > maximumItems) return false;
        var values = new string[items.Length];
        for (var index = 0; index < items.Length; index++)
        {
            if (!TryString(items[index], maximumLength, false, out var item)) return false;
            values[index] = item!;
        }
        parsed = values;
        return true;
    }

    private static bool TryEnum(JsonElement value, string[] allowed, out string? parsed)
    {
        parsed = null;
        return TryString(value, MaxKeyLength, false, out parsed)
               && allowed.Contains(parsed, StringComparer.Ordinal);
    }

    private static bool TryEnumArray(JsonElement value, string[] allowed, out string[]? parsed)
    {
        if (!TryStringArray(value, MaxKeyLength, allowed.Length, out parsed)) return false;
        var values = parsed!;
        return values.Distinct(StringComparer.Ordinal).Count() == values.Length
               && values.All(item => allowed.Contains(item, StringComparer.Ordinal));
    }

    private static bool TryInteger(JsonElement value, int minimum, int maximum, out int? parsed)
    {
        parsed = null;
        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out var number)
            || number < minimum || number > maximum) return false;
        parsed = number;
        return true;
    }

    private static bool TryBoolean(JsonElement value, out bool parsed)
    {
        parsed = false;
        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        parsed = value.GetBoolean();
        return true;
    }

    private static bool ValidUrl(string value)
    {
        if (value != value.Trim()) return false;
        if (string.Equals(value, "about:blank", StringComparison.Ordinal)) return true;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
               && uri.Scheme is "http" or "https"
               && !string.IsNullOrEmpty(uri.Host)
               && string.IsNullOrEmpty(uri.UserInfo);
    }

    private static bool ValidWorkspacePath(string value)
    {
        if (value != value.Trim() || Path.IsPathFullyQualified(value)
            || value.Contains('\\') || value.Contains('\0')) return false;
        var parts = value.Split('/');
        return parts.All(part => part.Length > 0 && part is not ("." or ".."));
    }

    private static bool ValidActionPath(string action, string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return action switch
        {
            "screenshot" => extension is ".png" or ".jpg" or ".jpeg" or ".webp",
            "pdf" => extension == ".pdf",
            "snapshot" => extension is ".md" or ".txt" or ".yml" or ".yaml",
            "state_save" or "state_load" => extension == ".json",
            "video_start" => extension == ".webm",
            _ => true
        };
    }

    private static string Bound(string value) =>
        TextBounds.Truncate(value, 100);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex SessionPattern();
}
