using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

/// <summary>One field of an elicitation form, normalized from the server's flat primitive schema.</summary>
/// <param name="Type">string, number, integer, boolean, enum (one choice) or multi_enum (several).</param>
internal sealed record McpElicitationField(string Name, string Type, string? Title, string? Description, bool Required,
    string? Format, int? MinLength, int? MaxLength, double? Minimum, double? Maximum, IReadOnlyList<McpElicitationOption>? Options,
    int? MinItems, int? MaxItems, JsonNode? Default);

internal sealed record McpElicitationOption(string Value, string Title);

/// <summary>
/// The form model of form-mode elicitation (docs/mcp.md#elicitation): MCP allows only a flat object
/// of primitive fields (strings with optional formats, numbers, integers, booleans, single and
/// multiple enums). Harness normalizes the requested schema into <see cref="McpElicitationField"/>s,
/// refuses anything else (the request is declined), and validates the owner's answer against the
/// same fields before it is sent.
/// </summary>
internal static partial class McpElicitationForm
{
    internal const int MaxFields = 32;
    internal const int MaxOptions = 100;
    internal const int MaxNameLength = 64;
    internal const int MaxTitleLength = 200;
    internal const int MaxDescriptionLength = 1000;
    internal const int MaxStringValueLength = 10_000;
    internal const int MaxSerializedBytes = 65_536;
    private static readonly string[] Formats = ["email", "uri", "date", "date-time"];

    internal static IReadOnlyList<McpElicitationField> Parse(JsonElement schema, out string? error)
    {
        error = null;
        var fields = new List<McpElicitationField>();
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            error = "the requested schema is not an object with properties";
            return [];
        }
        var required = schema.TryGetProperty("required", out var requiredValue) && requiredValue.ValueKind == JsonValueKind.Array
            ? requiredValue.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (var property in properties.EnumerateObject())
        {
            if (fields.Count == MaxFields)
            {
                error = $"the form has more than {MaxFields} fields";
                return [];
            }
            if (property.Name.Length is 0 or > MaxNameLength || !TextBounds.IsPersistable(property.Name))
            {
                error = "a field name is empty, longer than 64 characters or not valid text";
                return [];
            }
            if (Field(property.Name, property.Value, required.Contains(property.Name), out var fieldError) is not { } field)
            {
                error = $"field '{TextBounds.BoundDiagnostic(property.Name, 64)}': {fieldError}";
                return [];
            }
            fields.Add(field);
        }
        if (fields.Count == 0) error = "the form has no fields";
        else if (required.Any(name => fields.All(field => field.Name != name))) error = "a required field is not defined";
        return error is null ? fields : [];
    }

    private static McpElicitationField? Field(string name, JsonElement value, bool required, out string? error)
    {
        error = null;
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String)
        {
            error = "it has no primitive type";
            return null;
        }
        var title = Text(value, "title", MaxTitleLength);
        var description = Text(value, "description", MaxDescriptionLength);
        switch (typeValue.GetString())
        {
            case "string" when value.TryGetProperty("enum", out var values) || value.TryGetProperty("oneOf", out _):
                {
                    var options = value.TryGetProperty("oneOf", out var oneOf) ? Titled(oneOf) : Untitled(values,
                        value.TryGetProperty("enumNames", out var names) ? names : default);
                    if (options is null) { error = "its choices are not 1-100 distinct strings"; return null; }
                    var defaultValue = StringDefault(value);
                    if (defaultValue is not null && options.All(option => option.Value != defaultValue)) { error = "its default is not a choice"; return null; }
                    return new(name, "enum", title, description, required, null, null, null, null, null, options, null, null,
                        defaultValue is null ? null : JsonValue.Create(defaultValue));
                }
            case "string":
                {
                    var format = value.TryGetProperty("format", out var formatValue) && formatValue.ValueKind == JsonValueKind.String
                        ? formatValue.GetString() : null;
                    if (format is not null && !Formats.Contains(format)) { error = "its format is not email, uri, date or date-time"; return null; }
                    var minLength = Integer(value, "minLength");
                    var maxLength = Integer(value, "maxLength");
                    if (minLength is < 0 || maxLength is < 0 || minLength > maxLength) { error = "its length bounds are invalid"; return null; }
                    var defaultValue = StringDefault(value);
                    if (defaultValue is not null && !TextBounds.IsPersistable(defaultValue)) { error = "its default is not valid text"; return null; }
                    return new(name, "string", title, description, required, format, minLength, maxLength, null, null, null, null, null,
                        defaultValue is null ? null : JsonValue.Create(defaultValue));
                }
            case "number" or "integer":
                {
                    var minimum = Number(value, "minimum");
                    var maximum = Number(value, "maximum");
                    if (minimum > maximum) { error = "its minimum exceeds its maximum"; return null; }
                    var defaultValue = Number(value, "default");
                    var type = typeValue.GetString()!;
                    if (defaultValue is { } d && (type == "integer" && d != Math.Floor(d) || d < minimum || d > maximum))
                    { error = "its default is outside its bounds"; return null; }
                    return new(name, type, title, description, required, null, null, null, minimum, maximum, null, null, null,
                        defaultValue is { } number ? JsonValue.Create(number) : null);
                }
            case "boolean":
                {
                    var defaultValue = value.TryGetProperty("default", out var b) && b.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? JsonValue.Create(b.GetBoolean()) : null;
                    return new(name, "boolean", title, description, required, null, null, null, null, null, null, null, null, defaultValue);
                }
            case "array":
                {
                    if (!value.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Object) { error = "its items are not choices"; return null; }
                    var options = items.TryGetProperty("anyOf", out var anyOf) ? Titled(anyOf)
                        : items.TryGetProperty("enum", out var itemValues) ? Untitled(itemValues, default) : null;
                    if (options is null) { error = "its choices are not 1-100 distinct strings"; return null; }
                    var minItems = Integer(value, "minItems");
                    var maxItems = Integer(value, "maxItems");
                    if (minItems is < 0 || maxItems is < 0 || minItems > maxItems) { error = "its item bounds are invalid"; return null; }
                    JsonArray? defaultValue = null;
                    if (value.TryGetProperty("default", out var defaults) && defaults.ValueKind == JsonValueKind.Array)
                    {
                        var chosen = defaults.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null).ToArray();
                        if (chosen.Any(item => item is null || options.All(option => option.Value != item))) { error = "its default is not a list of choices"; return null; }
                        defaultValue = new JsonArray(chosen.Select(item => (JsonNode)JsonValue.Create(item!)).ToArray());
                    }
                    return new(name, "multi_enum", title, description, required, null, null, null, null, null, options, minItems, maxItems, defaultValue);
                }
            default:
                error = "its type is not a primitive (string, number, integer, boolean or an array of choices)";
                return null;
        }
    }

    private static string? Text(JsonElement value, string name, int maximum) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String && field.GetString() is { Length: > 0 } text
            ? TextBounds.Ellipsize(TextBounds.Repair(text), maximum) : null;

    private static string? StringDefault(JsonElement value) =>
        value.TryGetProperty("default", out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static int? Integer(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetInt32(out var number) ? number : null;

    private static double? Number(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.Number && field.TryGetDouble(out var number)
            && double.IsFinite(number) ? number : null;

    private static IReadOnlyList<McpElicitationOption>? Titled(JsonElement options)
    {
        if (options.ValueKind != JsonValueKind.Array) return null;
        var result = new List<McpElicitationOption>();
        foreach (var option in options.EnumerateArray())
        {
            if (option.ValueKind != JsonValueKind.Object || !option.TryGetProperty("const", out var constant)
                || constant.ValueKind != JsonValueKind.String) return null;
            var value = constant.GetString()!;
            result.Add(new(value, Text(option, "title", MaxTitleLength) ?? value));
        }
        return Valid(result) ? result : null;
    }

    private static IReadOnlyList<McpElicitationOption>? Untitled(JsonElement values, JsonElement names)
    {
        if (values.ValueKind != JsonValueKind.Array) return null;
        var titles = names.ValueKind == JsonValueKind.Array ? names.EnumerateArray().ToArray() : [];
        var result = new List<McpElicitationOption>();
        var index = 0;
        foreach (var item in values.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            var title = index < titles.Length && titles[index].ValueKind == JsonValueKind.String && titles[index].GetString() is { Length: > 0 } t
                ? TextBounds.Ellipsize(TextBounds.Repair(t), MaxTitleLength) : item.GetString()!;
            result.Add(new(item.GetString()!, title));
            index++;
        }
        return Valid(result) ? result : null;
    }

    private static bool Valid(List<McpElicitationOption> options) =>
        options.Count is >= 1 and <= MaxOptions
        && options.All(option => option.Value.Length is >= 1 and <= MaxTitleLength && TextBounds.IsPersistable(option.Value))
        && options.Select(option => option.Value).Distinct(StringComparer.Ordinal).Count() == options.Count;

    /// <summary>
    /// Validates an answer: an object with only declared fields, every required one, each of its
    /// field's type and constraints. Returns the content to send (numbers as numbers, choices as
    /// strings or string arrays), or an error naming the field (<c>content.&lt;name&gt;</c>).
    /// </summary>
    internal static Dictionary<string, JsonElement>? Validate(IReadOnlyList<McpElicitationField> fields, JsonElement content,
        out string? field, out string? error)
    {
        (field, error) = (null, null);
        if (content.ValueKind != JsonValueKind.Object)
        {
            (field, error) = ("content", "content must be an object of field values.");
            return null;
        }
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in content.EnumerateObject())
            if (fields.All(candidate => candidate.Name != property.Name) || result.ContainsKey(property.Name))
            {
                (field, error) = ("content", $"'{TextBounds.BoundDiagnostic(property.Name, 64)}' is not a field of this form.");
                return null;
            }
            else result[property.Name] = property.Value;
        foreach (var definition in fields)
        {
            var path = "content." + definition.Name;
            var label = definition.Title ?? definition.Name;
            if (!result.TryGetValue(definition.Name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                result.Remove(definition.Name);
                if (definition.Required) { (field, error) = (path, $"{label} is required."); return null; }
                continue;
            }
            if (Check(definition, value) is { } problem) { (field, error) = (path, $"{label} {problem}"); return null; }
        }
        return result;
    }

    private static string? Check(McpElicitationField field, JsonElement value)
    {
        switch (field.Type)
        {
            case "string":
                {
                    if (value.ValueKind != JsonValueKind.String) return "must be text.";
                    var text = value.GetString()!;
                    // Harness's own storage bound, in UTF-16 code units like every Harness text bound.
                    if (text.Length > MaxStringValueLength || !TextBounds.IsPersistable(text))
                        return $"must be valid text of at most {MaxStringValueLength} UTF-16 code units (most emoji count as two).";
                    // JSON Schema minLength / maxLength count Unicode code points (the text is valid, so each rune is one).
                    var length = text.EnumerateRunes().Count();
                    if (length < field.MinLength) return $"must be at least {field.MinLength} characters.";
                    if (length > field.MaxLength) return $"must be at most {field.MaxLength} characters.";
                    return field.Format switch
                    {
                        "email" when !Email().IsMatch(text) => "must be an email address.",
                        "uri" when !Uri3986().IsMatch(text) => "must be an absolute URI.",
                        "date" when !IsDate(text) => "must be a date (YYYY-MM-DD).",
                        "date-time" when !IsDateTime(text) => "must be a date and time with a time zone (RFC 3339).",
                        _ => null
                    };
                }
            case "number" or "integer":
                {
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number)) return "must be a number.";
                    if (field.Type == "integer" && number != Math.Floor(number)) return "must be a whole number.";
                    if (number < field.Minimum) return $"must be at least {field.Minimum.Value.ToString(CultureInfo.InvariantCulture)}.";
                    if (number > field.Maximum) return $"must be at most {field.Maximum.Value.ToString(CultureInfo.InvariantCulture)}.";
                    return null;
                }
            case "boolean":
                return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : "must be true or false.";
            case "enum":
                return value.ValueKind == JsonValueKind.String && field.Options!.Any(option => option.Value == value.GetString())
                    ? null : "must be one of the listed choices.";
            case "multi_enum":
                {
                    if (value.ValueKind != JsonValueKind.Array) return "must be a list of choices.";
                    var chosen = value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null).ToArray();
                    if (chosen.Any(item => item is null || field.Options!.All(option => option.Value != item))) return "must contain only the listed choices.";
                    if (chosen.Distinct(StringComparer.Ordinal).Count() != chosen.Length) return "must not repeat a choice.";
                    if (chosen.Length < field.MinItems) return $"needs at least {field.MinItems} choices.";
                    if (chosen.Length > field.MaxItems) return $"allows at most {field.MaxItems} choices.";
                    return null;
                }
            default:
                return "has an unsupported type.";
        }
    }

    // The format rules are exact grammars that web/src/mcpElicitationAnswers.ts implements identically (no
    // platform parser): whitespace is one explicit set, digits are ASCII, and \z ends the text
    // (.NET's $ would also match before a final newline).
    private const string Space = @"\t\n\v\f\r \u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF";

    [GeneratedRegex(@"^[^@" + Space + @"]+@[^@" + Space + @"]+\.[^@" + Space + @"]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Email();

    // RFC 3986 URI (scheme ":" hier-part [ "?" query ] [ "#" fragment ]) at the character level:
    // ASCII unreserved, sub-delims, ":" "@" "/" "?" (and "[" "]" of IP literals), valid
    // percent-encodings, and at most one "#". Relative references and non-ASCII text (IRIs) are not URIs.
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9+.\-]*:(?:[A-Za-z0-9\-._~!$&'()*+,;=:@/?\[\]]|%[0-9A-Fa-f]{2})*(?:#(?:[A-Za-z0-9\-._~!$&'()*+,;=:@/?]|%[0-9A-Fa-f]{2})*)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex Uri3986();

    [GeneratedRegex(@"^([0-9]{4})-([0-9]{2})-([0-9]{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Date();

    // RFC 3339 date-time with upper-case T and Z: seconds and an offset are required.
    [GeneratedRegex(@"^([0-9]{4})-([0-9]{2})-([0-9]{2})T([0-9]{2}):([0-9]{2}):([0-9]{2})(?:\.[0-9]+)?(?:Z|[+-]([0-9]{2}):([0-9]{2}))\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex DateTime3339();

    // A calendar date of years 0001-9999 (the range of a browser's date input).
    private static bool ValidDate(Match match) =>
        int.Parse(match.Groups[1].ValueSpan, CultureInfo.InvariantCulture) is var year and >= 1
        && int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture) is var month and >= 1 and <= 12
        && int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture) is var day and >= 1
        && day <= DateTime.DaysInMonth(year, month);

    private static bool IsDate(string text) => Date().Match(text) is { Success: true } match && ValidDate(match);

    private static bool IsDateTime(string text)
    {
        var match = DateTime3339().Match(text);
        static int Part(Match match, int group) => int.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture);
        return match.Success && ValidDate(match) && Part(match, 4) < 24 && Part(match, 5) < 60 && Part(match, 6) < 60
            && (!match.Groups[7].Success || Part(match, 7) < 24 && Part(match, 8) < 60);
    }

    internal static JsonArray ToJson(IReadOnlyList<McpElicitationField> fields) => new(fields.Select(field => (JsonNode)new JsonObject
    {
        ["name"] = field.Name,
        ["type"] = field.Type,
        ["title"] = field.Title,
        ["description"] = field.Description,
        ["required"] = field.Required,
        ["format"] = field.Format,
        ["minLength"] = field.MinLength,
        ["maxLength"] = field.MaxLength,
        ["minimum"] = field.Minimum,
        ["maximum"] = field.Maximum,
        ["options"] = field.Options is null ? null
            : new JsonArray(field.Options.Select(option => (JsonNode)new JsonObject { ["value"] = option.Value, ["title"] = option.Title }).ToArray()),
        ["minItems"] = field.MinItems,
        ["maxItems"] = field.MaxItems,
        ["default"] = field.Default?.DeepClone()
    }).ToArray());

    internal static IReadOnlyList<McpElicitationField> FromJson(JsonElement fields) => fields.EnumerateArray().Select(field =>
    {
        static string? Text(JsonElement value, string name) => value.GetProperty(name).ValueKind == JsonValueKind.String ? value.GetProperty(name).GetString() : null;
        static int? Int(JsonElement value, string name) => value.GetProperty(name).ValueKind == JsonValueKind.Number ? value.GetProperty(name).GetInt32() : null;
        static double? Double(JsonElement value, string name) => value.GetProperty(name).ValueKind == JsonValueKind.Number ? value.GetProperty(name).GetDouble() : null;
        var options = field.GetProperty("options");
        var defaultValue = field.GetProperty("default");
        return new McpElicitationField(Text(field, "name")!, Text(field, "type")!, Text(field, "title"), Text(field, "description"),
            field.GetProperty("required").GetBoolean(), Text(field, "format"), Int(field, "minLength"), Int(field, "maxLength"),
            Double(field, "minimum"), Double(field, "maximum"),
            options.ValueKind == JsonValueKind.Array
                ? options.EnumerateArray().Select(option => new McpElicitationOption(option.GetProperty("value").GetString()!,
                    option.GetProperty("title").GetString()!)).ToArray()
                : null,
            Int(field, "minItems"), Int(field, "maxItems"),
            defaultValue.ValueKind == JsonValueKind.Null ? null : JsonNode.Parse(defaultValue.GetRawText()));
    }).ToArray();
}

/// <summary>Presents new elicitation requests on another surface (channels); answers go to <see cref="McpElicitationService.AnswerAsync"/>.</summary>
internal interface IMcpElicitationObserver
{
    Task CreatedAsync(McpElicitationService.Created request, CancellationToken token);

    /// <summary>
    /// A request stopped being pending: answered (anywhere), closed when its call ended or
    /// expired, or closed at startup. Best effort and after the row changed, so a surface that
    /// must not miss one converges on the durable <c>mcp_elicitations</c> row, not this call.
    /// </summary>
    Task ResolvedAsync(McpElicitationService.Resolved request, CancellationToken token);
}

/// <summary>
/// Elicitation (docs/mcp.md#elicitation): a server asks the owner for input during a tool call, in
/// either era (2026-07-28 input requests of the call, legacy <c>elicitation/create</c> requests).
/// Each request becomes a pending <c>mcp_elicitations</c> row tied to the conversation, run and tool
/// execution, shown as a card in the transcript (the conversation snapshot lists pending rows) and
/// answered through <see cref="AnswerAsync"/>. The wait is bounded
/// (<c>Mcp:ElicitationTimeoutSeconds</c>, default 600) and then declined; runs nobody attends (cron
/// runs and subagent children) decline at once. The call's inactivity timeout pauses while the owner
/// is asked; its hard maximum still applies. Answers go to the server and are not stored. A pending
/// request lives in this process: after a restart its row is closed.
/// </summary>
internal sealed class McpElicitationService(IConfiguration configuration, McpStore store, AssistantDeltaBroadcaster broadcaster,
    IEnumerable<IMcpElicitationObserver> observers, ILogger<McpElicitationService> logger) : IHostedService
{
    internal const string TimeoutSetting = "Mcp:ElicitationTimeoutSeconds";
    internal const int MaxPendingPerConversation = 8;
    internal const int MaxMessageLength = 4000;
    private readonly ConcurrentDictionary<Guid, Waiter> waiters = new();

    /// <summary>How long a request waits for the owner (tests shorten it).</summary>
    internal TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(configuration.GetValue<int?>(TimeoutSetting) is { } seconds
        ? seconds is >= 30 and <= 900 ? seconds
            : throw new InvalidOperationException($"Configuration '{TimeoutSetting}' must be an integer from 30 to 900 seconds.")
        : 600);

    /// <summary>The tool call a request belongs to.</summary>
    internal sealed record CallContext(Guid OwnerUserId, Guid ConversationId, Guid RunId, Guid ToolExecutionId, Guid ServerId,
        string ServerName, string ToolName);

    /// <summary>A pending request as created, for observers that present it elsewhere.</summary>
    internal sealed record Created(Guid Id, CallContext Context, string Mode, string Message, IReadOnlyList<McpElicitationField>? Fields,
        string? Url, DateTimeOffset ExpiresAt);

    /// <summary>A request that is no longer pending, with its final status.</summary>
    internal sealed record Resolved(Guid Id, Guid OwnerUserId, Guid ConversationId, string Status);

    /// <summary>
    /// Records an answer's other effects in the transaction that settles the request (a channel
    /// answer finishes its inbound event and enqueues its confirmation there). False when they do
    /// not apply: the transaction then commits what the recorder changed and nothing is answered.
    /// </summary>
    internal delegate Task<bool> AnswerRecorder(NpgsqlConnection connection, NpgsqlTransaction transaction, string status,
        CancellationToken token);

    /// <summary>What happened to one request, for the tool receipt.</summary>
    internal sealed record Outcome(string Mode, string Message, string Status, string? Reason);

    /// <summary>The elicitor of one call; its outcomes are recorded in order.</summary>
    internal sealed class CallElicitor(McpElicitationService service, CallContext context) : IMcpElicitor
    {
        private readonly List<Outcome> outcomes = [];
        internal IReadOnlyList<Outcome> Outcomes { get { lock (outcomes) return outcomes.ToArray(); } }

        public async Task<McpElicitationResponse> ElicitAsync(McpElicitationRequest request, CancellationToken token)
        {
            var (response, outcome) = await service.RequestAsync(context, request, token);
            lock (outcomes) if (outcomes.Count < 16) outcomes.Add(outcome);
            return response;
        }
    }

    internal CallElicitor For(CallContext context) => new(this, context);

    private sealed class Waiter(CallContext context)
    {
        internal CallContext Context { get; } = context;
        internal TaskCompletionSource<McpElicitationResponse> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task<(McpElicitationResponse, Outcome)> RequestAsync(CallContext context, McpElicitationRequest request,
        CancellationToken token)
    {
        var message = TextBounds.Ellipsize(TextBounds.Repair(request.Message.Trim() is { Length: > 0 } text ? text : "(no message)"), MaxMessageLength);
        Outcome Result(string status, string? reason) => new(request.Mode, TextBounds.Ellipsize(message, 300), status, reason);
        IReadOnlyList<McpElicitationField>? fields = null;
        Uri? url = null;
        if (request.Mode == "url")
        {
            if (request.Url is not { Length: <= 2048 } address || !TextBounds.IsPersistable(address) || !Uri.TryCreate(address, UriKind.Absolute, out url)
                || !McpOAuthSettings.IsBrowserUrl(url) || url.UserInfo.Length > 0)
                return (McpElicitationResponse.Decline, Result("declined", "The URL is not an https:// (or loopback http://) address without credentials."));
        }
        else
        {
            string? error = null;
            fields = request.RequestedSchema is { } schema ? McpElicitationForm.Parse(schema, out error) : null;
            if (fields is not { Count: > 0 })
                return (McpElicitationResponse.Decline, Result("declined", $"The form is not a flat form of primitive fields ({error ?? "no schema"})."));
            if (System.Text.Encoding.UTF8.GetByteCount(McpElicitationForm.ToJson(fields).ToJsonString()) > McpElicitationForm.MaxSerializedBytes)
                return (McpElicitationResponse.Decline, Result("declined", "The form is too large to show."));
        }
        var id = Guid.NewGuid();
        // The connection is held only to record the request, not while it waits for the owner.
        await using (var ownerDb = await store.BeginAsync(context.OwnerUserId, token))
        {
            var connection = ownerDb.Connection;
            var transaction = ownerDb.Transaction;
            if (await RunAttendance.UnattendedAsync(connection, context.RunId, context.ConversationId, token))
                return (McpElicitationResponse.Decline, Result("declined", "Nobody attends this run (a scheduled run or a subagent), so the request was declined."));
            // Inserts of one conversation are serialized, so the limit holds under concurrent calls; a
            // request past its expiry no longer counts (closing it is best effort).
            await using (var fence = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended('mcp-elicitation:' || @conversation::text, 0))",
                connection, transaction))
            {
                fence.Parameters.AddWithValue("conversation", context.ConversationId);
                await fence.ExecuteNonQueryAsync(token);
            }
            await using var insert = new NpgsqlCommand("""
                INSERT INTO mcp_elicitations(id, owner_user_id, conversation_id, run_id, tool_execution_id, server_id, tool_name, mode,
                    message, fields, url, expires_at)
                SELECT @id, @owner, @conversation, @run, @execution, @server, @tool, @mode, @message, @fields, @url, clock_timestamp() + @timeout
                WHERE (SELECT count(*) FROM mcp_elicitations WHERE conversation_id=@conversation AND status='pending'
                    AND expires_at > clock_timestamp()) < @limit
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("owner", context.OwnerUserId);
            insert.Parameters.AddWithValue("conversation", context.ConversationId);
            insert.Parameters.AddWithValue("run", context.RunId);
            insert.Parameters.AddWithValue("execution", context.ToolExecutionId);
            insert.Parameters.AddWithValue("server", context.ServerId);
            insert.Parameters.AddWithValue("tool", context.ToolName);
            insert.Parameters.AddWithValue("mode", request.Mode == "url" ? "url" : "form");
            insert.Parameters.AddWithValue("message", message);
            insert.Parameters.Add("fields", NpgsqlDbType.Jsonb).Value = fields is null ? DBNull.Value : McpElicitationForm.ToJson(fields).ToJsonString();
            insert.Parameters.Add("url", NpgsqlDbType.Text).Value = url is null ? DBNull.Value : request.Url!;
            insert.Parameters.AddWithValue("timeout", Timeout);
            insert.Parameters.AddWithValue("limit", MaxPendingPerConversation);
            var inserted = await insert.ExecuteNonQueryAsync(token);
            await transaction.CommitAsync(token);
            if (inserted == 0)
                return (McpElicitationResponse.Decline, Result("declined", $"This conversation already has {MaxPendingPerConversation} pending requests."));
        }
        var waiter = new Waiter(context);
        waiters[id] = waiter;
        broadcaster.NotifyDurableStateChanged(context.OwnerUserId, context.ConversationId);
        var created = new Created(id, context, request.Mode == "url" ? "url" : "form", message, fields, url is null ? null : request.Url,
            DateTimeOffset.UtcNow + Timeout);
        try
        {
            foreach (var observer in observers)
            {
                // Other surfaces are best effort: the web card is the durable one.
                try { await observer.CreatedAsync(created, token); }
                catch (Exception exception) when (exception is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    if (logger.IsEnabled(LogLevel.Warning))
                        logger.LogWarning("Presenting MCP elicitation {ElicitationId} failed ({ErrorType})", id, exception.GetType().Name);
                }
            }
            var response = await waiter.Answer.Task.WaitAsync(Timeout, token);
            return (response, Result(StatusOf(response.Action), null));
        }
        catch (TimeoutException)
        {
            // The row decides: an answer committed just before the timer fired is delivered, as recorded.
            if (!await CloseAsync(context.OwnerUserId, context.ConversationId, id, "expired", $"Not answered within {Timeout.TotalMinutes:0.#} minutes."))
                try
                {
                    var response = await waiter.Answer.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
                    return (response, Result(StatusOf(response.Action), null));
                }
                catch (TimeoutException) { }
            return (McpElicitationResponse.Decline, Result("expired", $"Not answered within {Timeout.TotalMinutes:0.#} minutes; declined."));
        }
        catch (OperationCanceledException)
        {
            await CloseAsync(context.OwnerUserId, context.ConversationId, id, "cancelled", "The tool call ended before an answer.");
            throw;
        }
        finally
        {
            waiters.TryRemove(id, out _);
            broadcaster.NotifyDurableStateChanged(context.OwnerUserId, context.ConversationId);
        }
    }

    // The recorded status of an answer's action (accept, decline or cancel).
    private static string StatusOf(string action) => action switch { "accept" => "accepted", "decline" => "declined", _ => "cancelled" };

    // Best effort and bounded: a row left pending expires on its own and the snapshot hides it.
    // True when this closed the row (it was still pending).
    private async Task<bool> CloseAsync(Guid owner, Guid conversationId, Guid id, string status, string resolution)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var ownerDb = await store.ScopeAsync(owner, timeout.Token);
            var connection = ownerDb.Connection;
            await using var command = new NpgsqlCommand("""
                UPDATE mcp_elicitations SET status=@status, resolution=@resolution, resolved_at=clock_timestamp()
                WHERE id=@id AND status='pending'
                """, connection);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("resolution", resolution);
            if (await command.ExecuteNonQueryAsync(timeout.Token) == 0) return false;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (logger.IsEnabled(LogLevel.Warning))
                logger.LogWarning("Closing MCP elicitation {ElicitationId} failed ({ErrorType})", id, exception.GetType().Name);
            return false;
        }
        await NotifyResolvedAsync(new(id, owner, conversationId, status));
        return true;
    }

    // Other surfaces are best effort, as for creation; each observer is bounded.
    private async Task NotifyResolvedAsync(Resolved resolved)
    {
        foreach (var observer in observers)
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await observer.ResolvedAsync(resolved, timeout.Token);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                if (logger.IsEnabled(LogLevel.Warning))
                    logger.LogWarning("Reporting the resolution of MCP elicitation {ElicitationId} failed ({ErrorType})", resolved.Id,
                        exception.GetType().Name);
            }
    }

    // Read the committed outcome even when the call has ended. Only the resolver records expiry.
    internal async Task<string> ReadStatusAsync(Guid owner, Guid conversationId, Guid id, CancellationToken token)
    {
        await using var scope = await store.ScopeAsync(owner, token);
        await using var command = new NpgsqlCommand("""
            SELECT status FROM mcp_elicitations
            WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation
            """, scope.Connection, scope.Transaction);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("conversation", conversationId);
        return (string?)await command.ExecuteScalarAsync(token)
            ?? throw new McpException("elicitation_not_found", "The request for input was not found.");
    }

    /// <summary>
    /// The owner's answer: <c>accept</c> (with validated form content; for URL mode, consent),
    /// <c>decline</c> or <c>cancel</c>. Returns the resulting status.
    /// </summary>
    internal async Task<string> AnswerAsync(Guid owner, Guid conversationId, Guid id, string? action, JsonElement? content,
        CancellationToken token) =>
        (await AnswerAsync(owner, conversationId, id, action, content, null, token))!;

    /// <summary>
    /// An answer whose other effects <paramref name="record"/> writes in the same transaction as the
    /// request's status, so neither commits without the other; the server receives the answer only
    /// after that commit. Null when the recorder did not apply (nothing was answered).
    /// </summary>
    internal async Task<string?> AnswerAsync(Guid owner, Guid conversationId, Guid id, string? action, JsonElement? content,
        AnswerRecorder? record, CancellationToken token)
    {
        if (action is not ("accept" or "decline" or "cancel"))
            throw McpException.InvalidField("action", "action must be accept, decline or cancel.");
        if (action != "accept" && content is not null)
            throw McpException.InvalidField("content", "content is sent only with accept.");
        await using var ownerDb = await store.BeginAsync(owner, token);
        var connection = ownerDb.Connection;
        string mode;
        JsonElement? stored;
        await using (var read = new NpgsqlCommand("""
            SELECT mode, fields::text, status, expires_at > clock_timestamp()
            FROM mcp_elicitations WHERE id=@id AND owner_user_id=@owner AND conversation_id=@conversation
            """, connection))
        {
            read.Parameters.AddWithValue("id", id);
            read.Parameters.AddWithValue("owner", owner);
            read.Parameters.AddWithValue("conversation", conversationId);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) throw new McpException("elicitation_not_found", "The request for input was not found.");
            if (reader.GetString(2) != "pending" || !reader.GetBoolean(3))
                throw new McpException("elicitation_closed", "This request for input is no longer pending.");
            mode = reader.GetString(0);
            stored = reader.IsDBNull(1) ? null : JsonDocument.Parse(reader.GetString(1)).RootElement.Clone();
        }
        Dictionary<string, JsonElement>? answer = null;
        if (action == "accept" && mode == "form")
        {
            answer = McpElicitationForm.Validate(McpElicitationForm.FromJson(stored!.Value), content ?? JsonSerializer.SerializeToElement(new { }),
                out var field, out var error);
            if (answer is null) throw McpException.InvalidField(field!, error!);
        }
        else if (action == "accept" && content is not null)
            throw McpException.InvalidField("content", "A URL request takes no content; accept means you consent to open it.");
        if (!waiters.TryGetValue(id, out var waiter) || waiter.Context.OwnerUserId != owner)
        {
            await CloseAsync(owner, conversationId, id, "cancelled", "The tool call that asked is no longer running.");
            throw new McpException("elicitation_closed", "This request for input is no longer active (its tool call ended or Harness restarted).");
        }
        var status = StatusOf(action);
        var transaction = ownerDb.Transaction;
        if (record is not null && !await record(connection, transaction, status, token))
        {
            await ownerDb.CommitAsync(token);
            return null;
        }
        await using (var update = new NpgsqlCommand("""
            UPDATE mcp_elicitations SET status=@status, resolution='Answered by the owner.', resolved_at=clock_timestamp()
            WHERE id=@id AND status='pending' AND expires_at > clock_timestamp()
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("id", id);
            update.Parameters.AddWithValue("status", status);
            if (await update.ExecuteNonQueryAsync(token) == 0)
                throw new McpException("elicitation_closed", "This request for input is no longer pending.");
        }
        await ownerDb.CommitAsync(token);
        waiter.Answer.TrySetResult(new McpElicitationResponse(action, answer));
        await NotifyResolvedAsync(new(id, owner, conversationId, status));
        return status;
    }

    /// <summary>A pending request as the conversation snapshot lists it (docs/api.md).</summary>
    internal sealed record View(Guid Id, Guid ServerId, string ServerName, Guid RunId, Guid ToolExecutionId, string ToolName, string Mode,
        string Message, JsonElement? Fields, string? Url, DateTime CreatedAt, DateTime ExpiresAt);

    internal static async Task<IReadOnlyList<View>> ListPendingAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        Guid owner, Guid conversationId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT e.id, e.server_id, s.name, e.run_id, e.tool_execution_id, e.tool_name, e.mode, e.message, e.fields::text, e.url,
                e.created_at, e.expires_at
            FROM mcp_elicitations e JOIN mcp_servers s ON s.id=e.server_id
            WHERE e.conversation_id=@conversation AND e.owner_user_id=@owner AND e.status='pending' AND e.expires_at > clock_timestamp()
            ORDER BY e.created_at, e.id LIMIT @limit
            """, connection, transaction);
        command.Parameters.AddWithValue("conversation", conversationId);
        command.Parameters.AddWithValue("owner", owner);
        command.Parameters.AddWithValue("limit", MaxPendingPerConversation);
        await using var reader = await command.ExecuteReaderAsync(token);
        var views = new List<View>();
        while (await reader.ReadAsync(token))
            views.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3), reader.GetGuid(4), reader.GetString(5),
                reader.GetString(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : JsonDocument.Parse(reader.GetString(8)).RootElement.Clone(),
                reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetDateTime(10), reader.GetDateTime(11)));
        return views;
    }

    // Requests live in this process: rows a previous process left pending are closed at startup.
    public async Task StartAsync(CancellationToken token)
    {
        var closed = new List<Resolved>();
        foreach (var owner in await AccountDirectory.AllOwnersAsync(store.ConnectionString, token))
        {
            await using var ownerDb = await store.ScopeAsync(owner, token);
            await using var command = new NpgsqlCommand("""
                UPDATE mcp_elicitations SET status='cancelled', resolution='Harness restarted before an answer.', resolved_at=clock_timestamp()
                WHERE status='pending' AND owner_user_id=@owner
                RETURNING id, owner_user_id, conversation_id
                """, ownerDb.Connection);
            command.Parameters.AddWithValue("owner", owner);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) closed.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), "cancelled"));
        }
        foreach (var resolved in closed) await NotifyResolvedAsync(resolved);
    }

    public Task StopAsync(CancellationToken token)
    {
        foreach (var waiter in waiters.Values) waiter.Answer.TrySetResult(McpElicitationResponse.Cancel);
        return Task.CompletedTask;
    }
}
