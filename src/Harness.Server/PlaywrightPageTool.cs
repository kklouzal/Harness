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
    internal const string DefaultSession = "default";
    internal const int DefaultIdleMinutes = 30;
    /// <summary>A subagent works through one task without waiting for a person, and its browser counts against the few
    /// its owner may have open at once.</summary>
    internal const int SubagentIdleMinutes = 10;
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

    /// <summary>How long after such an action another call of its session starts at the earliest. Left alone, the CLI
    /// waits 500 ms after it and 500 ms more after requests it made; the image has it wait 200 (write-cli-config.cjs),
    /// so what a look right after it saw may come up to twice 300 ms later. A look in the next response comes later anyway.</summary>
    internal static readonly TimeSpan SettledAfterAction = TimeSpan.FromMilliseconds(600);

    // The actions after which the pinned CLI waits for their effects (its waitForCompletion).
    internal static bool Settles(Arguments arguments) => arguments.Action switch
    {
        "click" or "double_click" or "drag" or "drop" or "upload" or "dialog_accept" or "dialog_dismiss" or "evaluate" or "run_code" => true,
        "fill" or "type" => arguments.Submit,
        "press" => arguments.Key == "Enter",
        _ => false
    };

    private static readonly string[] MouseButtons = ["left", "middle", "right"];
    private static readonly string[] Modifiers =
        ["Alt", "Control", "ControlOrMeta", "Meta", "Shift"];
    private static readonly string[] ConsoleLevels = ["debug", "info", "warning", "error"];
    private static readonly string[] NetworkStates = ["online", "offline"];

    // One browser session, three tools by what the model is doing (docs/browser.md): playwright_page
    // opens and looks at pages, playwright_act acts on their element refs, playwright_inspect is the
    // devtools side. Each advertises only its own actions and the fields they accept (AllowedFields),
    // which keeps every tool within the per-tool advertisement budget; all three parse to the same
    // Arguments and run the same way.
    internal const string ActName = "playwright_act";
    internal const string InspectName = "playwright_inspect";
    internal static readonly string[] PageActions =
    [
        "open", "goto", "back", "forward", "reload", "find", "snapshot", "screenshot", "pdf",
        "resize", "tab_new", "tab_select", "tab_close", "status", "close"
    ];
    internal static readonly string[] ActActions =
    [
        "click", "double_click", "hover", "fill", "type", "press", "select", "check", "uncheck",
        "drag", "drop", "upload", "dialog_accept", "dialog_dismiss"
    ];
    internal static readonly string[] InspectActions =
    [
        "console", "requests", "request", "route", "routes", "unroute", "network", "evaluate", "run_code",
        "trace_start", "trace_stop", "video_start", "video_stop", "state_save", "state_load"
    ];

    // Every field the parser accepts; each tool advertises its actions' share.
    private static readonly JsonElement AllProperties = JsonSerializer.SerializeToElement(new
    {
        action = new
        {
            type = "string",
            @enum = Actions
        },
        url = new { type = "string", minLength = 1, maxLength = MaxUrlLength, description = "open/goto/tab_new: http(s) or about:blank. No file://." },
        device = new { type = "string", minLength = 1, maxLength = 128, description = "open: device preset; excludes mobile." },
        target = new
        {
            type = "string",
            minLength = 1,
            maxLength = MaxTargetLength,
            description = "Ref from snapshot/find (e.g. e12) or unique selector."
        },
        target2 = new { type = "string", minLength = 1, maxLength = MaxTargetLength, description = "Drag destination." },
        text = new { type = "string", maxLength = MaxTextLength, description = "fill/type/find text; prompt or route/drop body." },
        value = new { type = "string", maxLength = MaxTextLength, description = "select option." },
        key = new { type = "string", minLength = 1, maxLength = MaxKeyLength, description = "press: e.g. Enter, Control+A." },
        code = new { type = "string", minLength = 1, maxLength = MaxCodeLength, description = "evaluate: page expression or function. run_code: async page => {...} with page, JS built-ins, timers and fetch; never close page/context/browser." },
        pattern = new { type = "string", minLength = 1, maxLength = MaxPatternLength, description = "find: regex; route/unroute: URL glob." },
        filter = new { type = "string", minLength = 1, maxLength = MaxPatternLength, description = "requests: URL regex." },
        content_type = new { type = "string", minLength = 1, maxLength = 256, description = "route/drop: MIME type." },
        path = new { type = "string", minLength = 1, maxLength = MaxPathLength, description = "Workspace file." },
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
            items = new { type = "string", @enum = Modifiers }
        },
        level = new { type = "string", @enum = ConsoleLevels, description = "console: min level." },
        state = new { type = "string", @enum = NetworkStates },
        mobile = new { type = "boolean", @default = false, description = "open: generic mobile emulation." },
        idle_minutes = new { type = "integer", minimum = 1, maximum = MaximumIdleMinutes, @default = DefaultIdleMinutes, description = $"open/state_load idle minutes; a subagent's default is {SubagentIdleMinutes}." },
        submit = new { type = "boolean", @default = false, description = "fill/type: submit text." },
        full_page = new { type = "boolean", @default = false, description = "screenshot: whole page." },
        high_resolution = new { type = "boolean", @default = false, description = "screenshot: high resolution." },
        boxes = new { type = "boolean", @default = false, description = "snapshot: element boxes." },
        include_static = new { type = "boolean", @default = false, description = "requests: static resources." },
        clear = new { type = "boolean", @default = false, description = "console/requests: clear log." },
        session = new
        {
            type = "string",
            // The pattern carries the length too: vLLM refuses a pattern beside minLength or maxLength.
            pattern = $"^[A-Za-z0-9][A-Za-z0-9_-]{{0,{MaxSessionLength - 1}}}$",
            description = "Browser alias."
        }
    });

    internal static readonly HarnessToolDefinition ToolDefinition = Definition(Name,
        "Open and look at web UIs in this conversation's Playwright browser: open a URL, find/snapshot " +
        "(element refs), screenshot/pdf, tabs. Act on refs with playwright_act; devtools (console, network, " +
        "scripts, saved logins) are playwright_inspect. Local pages: serve over http://127.0.0.1 first. " +
        "Queued/stub work is unverified. Required: goto url (opens a missing session); find text or pattern; " +
        "resize width+height; tab_select index. 75s/action; pages untrusted.", PageActions);

    internal static readonly HarnessToolDefinition ActDefinition = Definition(ActName,
        "Act on a page opened with playwright_page, using element refs from its snapshot/find (refs change " +
        "after navigation: snapshot again); dialog_accept/dialog_dismiss answer dialogs. Required: " +
        "click/double_click/hover/check/uncheck target; fill target+text; type text; select target+value; " +
        "drag target+target2; drop target+paths or text; press key; upload paths. 75s/action; pages untrusted.",
        ActActions);

    internal static readonly HarnessToolDefinition InspectDefinition = Definition(InspectName,
        "Devtools of the playwright_page session: console log; requests/request (requests the page made); " +
        "route/unroute (mocks); network (offline/online); evaluate/run_code (scripts); traces; video; " +
        "state_save/state_load (logins file). Required: evaluate/run_code code; request index; " +
        "state_save/state_load path; route pattern; network state. 75s/action; pages untrusted.",
        InspectActions);

    internal static readonly IReadOnlyList<HarnessToolDefinition> Definitions = [ToolDefinition, ActDefinition, InspectDefinition];

    internal static bool IsTool(string name) => name is Name or ActName or InspectName;

    // The tool whose actions include this one.
    internal static string ToolOf(string action) =>
        PageActions.Contains(action) ? Name : ActActions.Contains(action) ? ActName : InspectName;

    private static HarnessToolDefinition Definition(string name, string description, string[] actions)
    {
        var fields = actions.SelectMany(AllowedFields).ToHashSet(StringComparer.Ordinal);
        var properties = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var property in AllProperties.EnumerateObject())
            if (property.Name == "action") properties["action"] = new { type = "string", @enum = actions };
            else if (fields.Contains(property.Name)) properties[property.Name] = property.Value;
        return new(name, description, JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties,
            required = new[] { "action" },
            additionalProperties = false
        }), RequiresStrictArguments: false);
    }

    // A call of one of the three tools: the arguments parse as for the session, and the action must
    // belong to the tool called.
    internal static bool TryParseArguments(string toolName, string argumentsJson, out Arguments? arguments,
        out string? error)
    {
        if (!TryParseArguments(argumentsJson, out arguments, out error))
        {
            // The three tools share one parser, whose texts name the first; an error names the tool that was called.
            if (toolName != Name && error != UnsupportedAction) error = error?.Replace(Name + " ", toolName + " ", StringComparison.Ordinal);
            return false;
        }
        var owner = ToolOf(arguments!.Action);
        if (owner == toolName) return true;
        error = $"{arguments.Action} is a {owner} action: call {owner} with these arguments.";
        arguments = null;
        return false;
    }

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
        int? IdleMinutes = null)
    {
        // A high-confidence correction applied by the parser (for example a loopback URL
        // without its scheme), reported once in the tool result. It is not serialized to
        // the execution runtime, which receives and revalidates only the corrected value.
        internal string? Correction { get; init; }

        /// <summary>How long a session that this action starts may stay idle when the model named no time. Set by Harness.</summary>
        public int? DefaultIdleMinutes { get; init; }
    }

    internal static bool TryParseArguments(
        string argumentsJson,
        out Arguments? arguments,
        out string? error)
    {
        arguments = null;
        error = null;
        Arguments? parsedArguments = null;
        string? parsedError = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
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

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(property.Name))
                    return Fail($"playwright_page arguments contain duplicate property '{Bound(property.Name)}'.");
                switch (property.Name)
                {
                    case "action":
                        if (!TryString(property.Value, MaxKeyLength, false, out action))
                            return Fail(UnsupportedAction);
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
                        // Results call the unnamed session "default" (SessionLabel), so that name means it.
                        if (session == DefaultSession) session = null;
                        break;
                    default:
                        if (actionForFieldErrors is not null)
                            return Fail(NotAccepted(
                                actionForFieldErrors, Bound(property.Name), AllowedFields(actionForFieldErrors)));
                        return Fail($"playwright_page arguments contain unsupported property '{Bound(property.Name)}'.");
                }
            }

            if (action is null || !Actions.Contains(action, StringComparer.Ordinal))
                return Fail(UnsupportedAction);
            string? correction = null;
            if (url is not null)
            {
                if (!TryNormalizeUrl(url, out var normalizedUrl, out correction, out var urlError))
                    return Fail(urlError!);
                url = normalizedUrl;
            }
            if (path is not null && !ValidWorkspacePath(path))
                return Fail("playwright_page 'path' must be workspace-relative without empty, '.' or '..' segments.");
            if (paths is not null && paths.Any(candidate => !ValidWorkspacePath(candidate)))
                return Fail("playwright_page upload 'paths' must be workspace-relative without empty, '.' or '..' segments.");
            if (path is not null && !ValidActionPath(action, path))
                return Fail($"playwright_page action '{action}' does not accept the file extension in 'path'; use {ActionPathExtensions(action)}.");

            var allowed = AllowedFields(action);
            var irrelevant = seen.FirstOrDefault(name => !allowed.Contains(name));
            if (irrelevant is not null)
                return Fail(NotAccepted(action, irrelevant, allowed));

            if (action == "goto" && url is null) return Required("goto", "url");
            if (action == "find" && ((text is null) == (pattern is null)
                                     || text is not null && string.IsNullOrWhiteSpace(text)))
                return Fail("playwright_page action 'find' requires exactly one of 'text' or 'pattern'. " +
                            $"Example: {Example("find")}.");
            if (action is "click" or "double_click" or "hover" or "fill" or "select"
                or "check" or "uncheck" or "drag" or "drop" && target is null)
                return Required(action, "target");
            if (action == "drag" && target2 is null) return Required("drag", "target2");
            if (action == "drop" && paths is null && !seen.Contains("text"))
                return Fail($"playwright_page action 'drop' requires 'paths' and/or 'text'. Example: {Example("drop")}.");
            if (action == "drop" && contentType is not null && !seen.Contains("text"))
                return Fail("playwright_page action 'drop' accepts 'content_type' only with 'text'.");
            if (action == "fill" && !seen.Contains("text"))
                return Fail("playwright_page action 'fill' requires 'text'; an empty string clears the field. " +
                            $"Example: {Example("fill")}.{Received()}");
            if (action == "type" && !seen.Contains("text")) return Required("type", "text");
            if (action == "press" && key is null) return Required("press", "key");
            if (action == "select" && !seen.Contains("value")) return Required("select", "value");
            if (action == "upload" && paths is null) return Required("upload", "paths");
            if (action == "resize" && (width is null || height is null))
                return Fail($"playwright_page action 'resize' requires 'width' and 'height'. Example: {Example("resize")}.");
            if (action == "tab_select" && index is null) return Required("tab_select", "index");
            if (action == "state_save" && path is null) return Required("state_save", "path");
            if (action == "state_load" && path is null) return Required("state_load", "path");
            if (action == "request" && (index is null || index == 0))
                return Fail($"playwright_page action 'request' requires 1-based 'index' from requests. Example: {Example("request")}.");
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
                includeStatic, clear, device, mobile, session, idleMinutes)
            {
                Correction = correction
            };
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

        // Names only validated field names, never values, so the model can see what
        // actually arrived (a provider parser may have dropped an argument).
        bool Required(string requiredAction, string field) =>
            Fail($"playwright_page action '{requiredAction}' requires '{field}'. " +
                 $"Example: {Example(requiredAction)}.{Received()}");

        string Received() =>
            $" Received fields: {string.Join(", ", seen.Order(StringComparer.Ordinal))}.";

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

    private static readonly string UnsupportedAction =
        $"playwright_page requires 'action' as a string, one of: {string.Join(", ", Actions)}. " +
        "Example: {\"action\":\"open\",\"url\":\"https://example.com/\"}.";

    private static string NotAccepted(string action, string field, HashSet<string> allowed) =>
        $"playwright_page action '{action}' does not accept '{field}'. " +
        $"Accepted fields: {string.Join(", ", allowed.Order(StringComparer.Ordinal))}." +
        (action, field) switch
        {
            ("type", "target") => " type writes into the focused element; use fill with target and text, or click the target first.",
            ("fill" or "type" or "find" or "dialog_accept", "value") => " Put the text in 'text'.",
            ("find", "target") => " find searches the whole page; use snapshot with target to inspect one element.",
            ("open" or "goto" or "tab_new", "target") => " Put the address in 'url'.",
            (_, "paths") when allowed.Contains("path") => " Use one 'path' string.",
            (_, "path") when allowed.Contains("paths") => " Use 'paths', an array of workspace-relative files.",
            _ => $" Example: {Example(action)}."
        };

    // One valid call per action, used only in corrective errors (zero recurring prompt cost).
    internal static string Example(string action) => action switch
    {
        "open" or "goto" or "tab_new" => $"{{\"action\":\"{action}\",\"url\":\"https://example.com/\"}}",
        "click" or "double_click" or "hover" or "check" or "uncheck" =>
            $"{{\"action\":\"{action}\",\"target\":\"e12\"}} (a ref from snapshot/find or a unique selector)",
        "fill" => "{\"action\":\"fill\",\"target\":\"e12\",\"text\":\"hello\"}",
        "type" => "{\"action\":\"type\",\"text\":\"hello\"}",
        "press" => "{\"action\":\"press\",\"key\":\"Enter\"}",
        "select" => "{\"action\":\"select\",\"target\":\"e5\",\"value\":\"CA\"}",
        "drag" => "{\"action\":\"drag\",\"target\":\"e3\",\"target2\":\"e4\"}",
        "drop" => "{\"action\":\"drop\",\"target\":\"e3\",\"paths\":[\"fixtures/a.txt\"]}",
        "upload" => "{\"action\":\"upload\",\"paths\":[\"fixtures/a.txt\"]}",
        "find" => "{\"action\":\"find\",\"text\":\"Sign in\"}",
        "snapshot" => "{\"action\":\"snapshot\",\"depth\":4}",
        "resize" => "{\"action\":\"resize\",\"width\":1280,\"height\":720}",
        "tab_select" or "tab_close" => $"{{\"action\":\"{action}\",\"index\":0}}",
        "screenshot" => "{\"action\":\"screenshot\",\"path\":\"shots/page.png\"}",
        "pdf" => "{\"action\":\"pdf\",\"path\":\"out/page.pdf\"}",
        "state_save" or "state_load" => $"{{\"action\":\"{action}\",\"path\":\"auth/state.json\"}}",
        "request" => "{\"action\":\"request\",\"index\":1}",
        "route" => "{\"action\":\"route\",\"pattern\":\"**/api/*\",\"text\":\"[]\"}",
        "unroute" => "{\"action\":\"unroute\",\"pattern\":\"**/api/*\"}",
        "network" => "{\"action\":\"network\",\"state\":\"offline\"}",
        "console" => "{\"action\":\"console\",\"level\":\"error\"}",
        "requests" => "{\"action\":\"requests\",\"filter\":\"/api/\"}",
        "evaluate" => "{\"action\":\"evaluate\",\"code\":\"() => document.title\"}",
        "run_code" => "{\"action\":\"run_code\",\"code\":\"async page => await page.title()\"}",
        "dialog_accept" => "{\"action\":\"dialog_accept\",\"text\":\"yes\"}",
        "video_start" => "{\"action\":\"video_start\",\"path\":\"out/demo.webm\"}",
        _ => $"{{\"action\":\"{action}\"}}"
    };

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

    /// <summary>
    /// The workspace files an action names, for path deny rules: upload/drop files and a loaded
    /// state are read (their bytes reach the page or the browser context), output paths are written.
    /// </summary>
    internal static IEnumerable<ToolPathAccess> PolicyPaths(Arguments arguments)
    {
        foreach (var path in arguments.Paths ?? []) yield return new(path, PathAccess.Read);
        if (arguments.Path is not { } single) yield break;
        if (arguments.Action == "state_load") yield return new(single, PathAccess.Read);
        else if (IsOutputPathAction(arguments.Action)) yield return new(single, PathAccess.Write);
    }

    internal static string SessionLabel(Arguments arguments) => arguments.Session ?? DefaultSession;

    internal static object ToProviderPayload(PlaywrightPageResult result, string? argumentCorrection = null,
        PlaywrightWorktreeMirror.Outcome? mirror = null)
    {
        // A null result or error says nothing and stays in the conversation, so neither is written.
        var payload = new Dictionary<string, object?>
        {
            ["status"] = result.Status,
            ["action"] = result.Action,
            ["session"] = result.Session
        };
        if (result.Result is not null) payload["result"] = result.Result;
        if (result.Error is not null) payload["error"] = result.Error;
        var note = string.Join(" ", new[] { argumentCorrection, result.Note }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        if (note.Length > 0) payload["note"] = note;
        // A worktree-rooted conversation's copies (PlaywrightWorktreeMirror): its file tools do not see the agent workspace.
        var mirrored = mirror is { Paths.Count: > 0 };
        if (mirror is { Paths: [var only] }) payload["worktree_path"] = only;
        else if (mirrored) payload["worktree_paths"] = mirror!.Paths;
        if (mirror?.Note is { } mirrorNote) payload["worktree_note"] = mirrorNote;
        else if (mirrored)
            payload["worktree_note"] = "The browser saves in the agent workspace; worktree_path is the copy media_view, file tools " +
                                       "and exec see here. .playwright-cli/ is git-excluded: in Build mode move a file out with exec " +
                                       "to keep it in the project.";
        if (mirror is { Failures.Count: > 0 })
            payload["mirror_error"] = "Not copied into the worktree, so file tools here cannot read it: " + string.Join("; ", mirror.Failures);
        var guidance = Guidance(result, mirrored);
        if (guidance is not null) payload["guidance"] = guidance;
        return payload;
    }

    // Translates recurring pinned-CLI failure shapes into the next correct Harness call.
    // Matching is on the CLI's own fixed wording; page-originated errors (prefixed
    // "page.evaluate:") are never attributed to the run_code sandbox.
    private static string? Guidance(PlaywrightPageResult result, bool mirrored = false)
    {
        if (result.Status == "succeeded")
            return result.Action is "screenshot" or "video_stop"
                ? "Artifact captured; its pixels have not been supplied to you. For visual inspection, call media_view with the returned "
                  + (mirrored ? "worktree_path" : "workspace path") + "; do not encode media into text."
                : null;
        var error = result.Error ?? "";
        var specific =
            error.Contains(" is blocked by an open ", StringComparison.Ordinal)
                ? "A JavaScript dialog or file chooser is blocking the page. Resolve it first with dialog_accept (text answers a prompt), dialog_dismiss, or upload for a file chooser, then retry."
            : error.Contains(" requires an open dialog.", StringComparison.Ordinal)
              || error.Contains(" requires an open file chooser.", StringComparison.Ordinal)
                ? "No dialog or file chooser is open. Trigger it first (for example click the button or file input), then call this action."
            : error.Contains("does not match any elements", StringComparison.Ordinal)
                ? "target matched nothing. Locate the element with find (text or pattern) or snapshot and pass its ref (e.g. e12) as target; refs change after navigation."
            : error.Contains("not found in the current page snapshot", StringComparison.Ordinal)
                ? "An element ref belongs to the page as it was when find or snapshot returned it; a reload, a navigation or another tab has new refs. Run find or snapshot again and pass a ref from that result."
            : result.Action == "open" && error.Contains("Unknown device \"", StringComparison.Ordinal)
                ? "device is not a preset name the browser knows, so nothing was opened. Open again with a Playwright preset such as \"iPhone 15\" or \"Pixel 7\", or with mobile true for a generic phone."
            : error.Contains("ERR_CONNECTION_REFUSED", StringComparison.Ordinal)
                ? "Nothing accepted the connection at that address. Start the server first (exec with background true), confirm with exec_status that the job is running (a queued job has not started) and listens on this host/port, then retry."
            : result.Action == "evaluate" && error.StartsWith("SyntaxError", StringComparison.Ordinal)
              && !error.Contains("JSON", StringComparison.Ordinal)
                ? "evaluate parses code as one JavaScript expression run in the page: pass an expression (document.title) or a function (() => { const n = 1; return n; }). Statements such as const, let, return or ';' need the function form."
            : result.Action == "run_code" && (error.StartsWith("SyntaxError", StringComparison.Ordinal)
                                              && !error.Contains("JSON", StringComparison.Ordinal)
                                              || error.Contains("__fn__ is not a function", StringComparison.Ordinal))
                ? "run_code code must be one JavaScript function expression called with page, e.g. async page => { await page.click('#go'); return await page.title(); }. Put statements inside its body; TypeScript syntax is not supported."
            : result.Action == "run_code" && RunCodeMissingGlobal().IsMatch(error)
                ? "run_code runs in an isolated context with page, JavaScript built-ins, timers and fetch: use page.evaluate(() => ...) for window/document state. There is no require or process."
            : null;
        var rollback = result.Action is "run_code" or "evaluate"
            ? "Earlier page changes or artifact writes may have completed; failure does not roll them back. Inspect current state before repeating mutations."
            : null;
        return specific is null ? rollback : rollback is null ? specific : $"{specific} {rollback}";
    }

    [GeneratedRegex("^ReferenceError: (?:requestAnimationFrame|window|document|navigator|location|localStorage|sessionStorage|require|process|module|exports) is not defined",
        RegexOptions.CultureInvariant)]
    private static partial Regex RunCodeMissingGlobal();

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
               && TextBounds.IsPersistable(parsed)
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
        var count = value.GetArrayLength();
        if (count == 0 || count > maximumItems) return false;
        var values = new string[count];
        for (var index = 0; index < count; index++)
        {
            if (!TryString(value[index], maximumLength, false, out var item)) return false;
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

    private const string ServeWorkspaceFile =
        "To view a workspace file, serve its directory over loopback HTTP first, e.g. exec " +
        "{\"command\":\"python3 -m http.server 8765 --bind 127.0.0.1 --directory site\",\"background\":true,\"timeout_seconds\":-1}, " +
        "then use http://127.0.0.1:8765/index.html.";

    // Applies only corrections whose meaning is unambiguous and grants no new reach:
    // surrounding whitespace, and a missing http:// on an explicit loopback host (local
    // servers are plain HTTP; a schemeless public name could be a file name, so it is
    // rejected). Errors never echo the URL, which may carry tokens.
    internal static bool TryNormalizeUrl(
        string value,
        out string? normalized,
        out string? correction,
        out string? error)
    {
        normalized = null;
        correction = null;
        error = null;
        var trimmed = value.Trim();
        var notes = new List<string>(2);
        if (trimmed.Length != value.Length) notes.Add("surrounding whitespace was removed");
        if (!ValidUrl(trimmed) && LoopbackWithoutScheme().IsMatch(trimmed)
            && ValidUrl("http://" + trimmed))
        {
            trimmed = "http://" + trimmed;
            notes.Add("http:// was added to the loopback address");
        }
        if (ValidUrl(trimmed))
        {
            normalized = trimmed;
            if (notes.Count > 0)
                correction = $"url corrected: {string.Join("; ", notes)}. Send absolute URLs such as http://127.0.0.1:8000/.";
            return true;
        }

        const string allowed = "playwright_page 'url' must be an absolute http(s) URL (e.g. https://example.com/) or about:blank.";
        Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed);
        error = trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            ? $"{allowed} file: URLs are blocked. {ServeWorkspaceFile}"
            : parsed is { Scheme: "http" or "https" } && !string.IsNullOrEmpty(parsed.UserInfo)
                ? $"{allowed} Remove the embedded credentials (user:password@); sign in through the page or restore saved state with state_load."
                : trimmed.StartsWith("http:", StringComparison.OrdinalIgnoreCase)
                  || trimmed.StartsWith("https:", StringComparison.OrdinalIgnoreCase)
                    ? $"{allowed} Write it as scheme://host/path."
                    : !trimmed.Contains(':', StringComparison.Ordinal) || trimmed.StartsWith('/')
                      || LoopbackWithoutScheme().IsMatch(trimmed) || SchemelessHost().IsMatch(trimmed)
                        ? $"{allowed} Add the scheme: https:// for websites, http:// for local servers (http://127.0.0.1:PORT/path). {ServeWorkspaceFile}"
                        : $"{allowed} Other schemes (data:, javascript:, chrome:, ...) are blocked.";
        return false;
    }

    [GeneratedRegex("^(?:localhost|127\\.\\d{1,3}\\.\\d{1,3}\\.\\d{1,3}|\\[::1\\])(?::\\d{1,5})?(?:[/?#].*)?\\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LoopbackWithoutScheme();

    [GeneratedRegex("^[A-Za-z0-9-]+(?:\\.[A-Za-z0-9-]+)+(?::\\d{1,5})?(?:[/?#].*)?\\z",
        RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex SchemelessHost();

    private static bool ValidWorkspacePath(string value)
    {
        if (value != value.Trim() || Path.IsPathFullyQualified(value)
            || value.Contains('\\') || value.Contains('\0')) return false;
        var parts = value.Split('/');
        return parts.All(part => part.Length > 0 && part is not ("." or ".."));
    }

    private static string[]? PathExtensions(string action) => action switch
    {
        "screenshot" => [".png", ".jpg", ".jpeg", ".webp"],
        "pdf" => [".pdf"],
        "snapshot" => [".md", ".txt", ".yml", ".yaml"],
        "state_save" or "state_load" => [".json"],
        "video_start" => [".webm"],
        _ => null
    };

    private static bool ValidActionPath(string action, string path) =>
        PathExtensions(action) is not { } extensions || extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private static string ActionPathExtensions(string action) => string.Join(", ", PathExtensions(action) ?? []);

    private static string Bound(string value) =>
        TextBounds.BoundDiagnostic(value, 100);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SessionPattern();
}
