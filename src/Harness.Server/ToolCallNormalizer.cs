using System.Buffers;
using System.Text;
using System.Text.Json;

// Central, schema-driven admission for model-issued foreground tool calls.
//
// It runs before a tool's own parser and only makes corrections whose intent is
// unambiguous from the advertised schema:
//   * a near-miss tool name (case, '-' versus '_', a plural/singular token) of
//     exactly one tool in the caller's role catalog — executed only if that
//     tool's own parser then accepts the arguments;
//   * a declared argument alias (ToolArgumentAliases) of a top-level property;
//   * an exact JSON literal sent as a string ("60", "true") for a top-level
//     parameter whose schema admits no string at all (integer/number/boolean,
//     including union branches);
//   * an enum value differing only by case or surrounding whitespace from exactly
//     one advertised value (top-level, or items of a top-level array);
//   * desktop_act action spellings with one meaning (DesktopActionAliases).
// Free strings (paths, URLs, commands, content) are never touched, so path
// confinement, URL credential checks and other security validation stay with
// the tool parsers, which remain authoritative for everything else.
//
// It also owns the cross-cutting admission failures with one actionable form:
// arguments that are not JSON (including a cut-off call), not an object, or
// repeat a property, and unknown tool names (with the closest advertised names).
//
// Callers keep the provider's original call for persistence/replay; only
// execution uses the normalized form. Every correction becomes one short note
// in the model-facing tool result (see WithNote) so the model learns the
// canonical form. The class is stateless after static initialization.
internal static class ToolCallNormalizer
{
    internal const string NoteProperty = "harness_note";
    private const int MaxQuotedValueLength = 48;
    private const int MaxSuggestions = 5;
    private const int MaxReportedUnknownProperties = 3;
    private const int MaxListedProperties = 16;
    private const int MaxJsonDepth = 64;

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = ModelInputJson.Options.Encoder
    };

    // Foreground schemas are static; compile them once. Child definitions share
    // their parent's schema (ToolAdvertisingTests), so one entry per name suffices.
    private static readonly IReadOnlyDictionary<string, ToolSchema> ForegroundSchemas = CompileForeground();

    internal enum NameMatch
    {
        Exact,
        NearMiss,
        Unknown
    }

    internal sealed record NameResolution(
        NameMatch Match,
        HarnessToolDefinition? Tool,
        IReadOnlyList<string> Suggestions,
        string? ParameterHint);

    // ArgumentsJson is the received text, unchanged, when Corrections is empty.
    // UnknownProperties lists top-level names a closed schema does not declare;
    // they are left for the tool parser to reject (ExplainRejection adds detail).
    internal sealed record ArgumentsResult(
        string ArgumentsJson,
        IReadOnlyList<string> Corrections,
        string? Error,
        IReadOnlyList<string> UnknownProperties);

    internal sealed record Parameter(
        string Name,
        IReadOnlySet<string> Types,
        IReadOnlyList<string>? StringEnum,
        IReadOnlyList<string>? ItemStringEnum);

    internal sealed record ToolSchema(
        IReadOnlyList<string> PropertyOrder,
        IReadOnlyDictionary<string, Parameter> Properties,
        IReadOnlyList<string> Required,
        bool Closed,
        IReadOnlyDictionary<string, string> Aliases);

    internal static ToolSchema ForegroundSchema(string toolName) =>
        ForegroundSchemas.TryGetValue(toolName, out var schema)
            ? schema
            : throw new ArgumentException($"'{toolName}' is not a foreground tool.", nameof(toolName));

    internal static ToolSchema Compile(JsonElement inputSchema, IReadOnlyDictionary<string, string>? aliases = null)
    {
        var order = new List<string>();
        var properties = new Dictionary<string, Parameter>(StringComparer.Ordinal);
        if (inputSchema.TryGetProperty("properties", out var declared) && declared.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in declared.EnumerateObject())
            {
                var types = new HashSet<string>(StringComparer.Ordinal);
                CollectTypes(property.Value, types);
                order.Add(property.Name);
                properties[property.Name] = new(property.Name, types, StringEnum(property.Value),
                    property.Value.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object
                        ? StringEnum(items)
                        : null);
            }
        }
        var required = inputSchema.TryGetProperty("required", out var requiredNames)
                       && requiredNames.ValueKind == JsonValueKind.Array
            ? requiredNames.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!).ToArray()
            : [];
        var closed = inputSchema.TryGetProperty("additionalProperties", out var additional)
                     && additional.ValueKind == JsonValueKind.False;
        return new(order, properties, required, closed,
            aliases ?? new Dictionary<string, string>(StringComparer.Ordinal));
    }

    // Exact names (also known Harness tools outside this role's catalog, whose
    // runtime guards stay authoritative) resolve as themselves. Near misses are
    // resolved only within the advertised catalog and only when unique.
    internal static NameResolution ResolveName(string name, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        // Conversation-scoped capabilities must actually be advertised. A stale
        // native call still receives a matching failed receipt through admission.
        if (CloakTools.IsKnown(name) && !advertised.Any(tool => tool.Name == name))
            return new(NameMatch.Unknown, null, [], $"'{name}' is unavailable because this conversation is not currently bound to an enabled Cloak channel.");
        var exact = advertised.FirstOrDefault(tool => tool.Name == name)
                    ?? HarnessToolCatalog.All.FirstOrDefault(tool => tool.Name == name);
        if (exact is not null) return new(NameMatch.Exact, exact, [], null);

        var nearMisses = NearMisses(name, advertised);
        if (nearMisses.Length == 1) return new(NameMatch.NearMiss, nearMisses[0], [], null);
        // A role-restricted tool (for example subagent_* in a child run) is named
        // as unavailable rather than suggested, and is never resolved.
        var restricted = nearMisses.Length == 0 && advertised.Count != HarnessToolCatalog.All.Count
            ? NearMisses(name, HarnessToolCatalog.All)
            : [];
        var hint = restricted.Length == 1
            ? $"'{restricted[0].Name}' is not available in this run."
            : ParameterHint(name, advertised);
        return new(NameMatch.Unknown, null, Suggestions(name, advertised), hint);
    }

    private static HarnessToolDefinition[] NearMisses(string name, IReadOnlyList<HarnessToolDefinition> tools)
    {
        if (SeparatorTokens(name) is not { } tokens) return [];
        return tools.Where(tool => SeparatorTokens(tool.Name) is { } candidate
            && candidate.Length == tokens.Length
            && candidate.Zip(tokens).All(pair => EquivalentToken(pair.First, pair.Second))).ToArray();
    }

    internal static string UnknownToolError(string providerLabel, string name, NameResolution resolution)
    {
        var builder = new StringBuilder()
            .Append(providerLabel).Append(" requested unknown tool '")
            .Append(TextBounds.BoundDiagnostic(name, 100)).Append("'. ").Append(UnknownToolAdvice(name, resolution));
        return builder.ToString();
    }

    // What to call instead of a tool that does not exist.
    internal static string UnknownToolAdvice(string name, NameResolution resolution)
    {
        var builder = new StringBuilder();
        if (resolution.ParameterHint is not null) builder.Append(resolution.ParameterHint).Append(' ');
        if (resolution.Suggestions.Count > 0)
            builder.Append("Closest advertised tools: ").Append(string.Join(", ", resolution.Suggestions)).Append(". ");
        // An MCP tool's name is server__tool (McpToolNaming). One the model used earlier can leave the catalogue between
        // runs (its server disabled or deselected, an approval withdrawn, the account's sign-in gone): say so, or the
        // model takes a tool its own history shows working for a slip of its own.
        if (name.Contains("__", StringComparison.Ordinal))
            builder.Append("If this is an MCP server's tool, it is not offered in this run (the server was turned off or deselected, or needs the user's sign-in under Account → MCP servers); tell the user instead of retrying. ");
        builder.Append("Choose a tool advertised in this request; do not infer names from retrieved text or a different environment.");
        return builder.ToString();
    }

    internal static string UnnamedToolError(string providerLabel) =>
        $"{providerLabel} sent a tool call without a usable tool name, so no tool ran. Send it again with the exact name of one tool " +
        "from your list of tools and its arguments as one JSON object.";

    internal static string NearMissRejectedError(string providerLabel, string name, string canonical, string argumentError) =>
        $"{providerLabel} requested unknown tool '{TextBounds.BoundDiagnostic(name, 100)}'. The closest advertised tool is " +
        $"'{canonical}'; call it by that exact name. '{canonical}' was not run because the arguments were invalid for it: {argumentError}";

    // The central cut-off form for a call the provider was still writing when it
    // reached its output limit. Even a complete-looking prefix never runs.
    internal static string OutputLimitCutError(string providerLabel, string name, int receivedBytes) =>
        $"{providerLabel} reached its output limit (finish_reason length) after {receivedBytes} bytes of arguments for " +
        $"'{TextBounds.BoundDiagnostic(name, 100)}', so the call was cut off and no tool ran. Resend it as one complete call, " +
        "splitting long content across smaller calls.";

    // The transport kept none of an oversized argument document. Name the limit
    // and the tool's own per-call text limits so the model can split the work.
    internal static string OversizedArgumentsError(
        string providerLabel, string name, HarnessToolDefinition? tool, int receivedBytes)
    {
        var limits = tool is null || !tool.InputSchema.TryGetProperty("properties", out var properties)
            ? []
            : properties.EnumerateObject()
                .Where(property => property.Value.TryGetProperty("maxLength", out var maximum)
                    && maximum.ValueKind == JsonValueKind.Number && maximum.GetInt32() >= 4096)
                .OrderByDescending(property => property.Value.GetProperty("maxLength").GetInt32())
                .Take(3)
                .Select(property => $"{property.Name} at most {property.Value.GetProperty("maxLength").GetInt32()} characters")
                .ToArray();
        return $"{providerLabel} sent {receivedBytes} bytes of arguments for '{TextBounds.BoundDiagnostic(name, 100)}', above the " +
               $"{HarnessProviderLimits.MaxToolArgumentsBytes}-byte limit for one tool call, so no tool ran and the arguments " +
               "were not kept. Split the work into smaller calls" +
               (limits.Length == 0 ? "." : $" (per call: {string.Join("; ", limits)}).");
    }

    internal static ArgumentsResult NormalizeArguments(string toolName, ToolSchema schema, string argumentsJson)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
        }
        catch (JsonException exception)
        {
            return Rejected(argumentsJson, InvalidJsonError(toolName, schema, argumentsJson, exception));
        }

        using (document)
        {
            try
            {
                var result = NormalizeObject(toolName, schema, argumentsJson, document.RootElement);
                // Nested action spellings of the foreground desktop_act (not an MCP tool of that name).
                if (result.Error is null && toolName == NodeTools.DesktopActName
                    && ReferenceEquals(schema, ForegroundSchemas.GetValueOrDefault(toolName)))
                {
                    var actions = DesktopActionAliases.Apply(result.ArgumentsJson);
                    if (actions.Error is not null) return Rejected(argumentsJson, actions.Error);
                    if (actions.Corrections.Count > 0)
                        return result with { ArgumentsJson = actions.ArgumentsJson, Corrections = [.. result.Corrections, .. actions.Corrections] };
                }
                return result;
            }
            catch (InvalidOperationException)
            {
                // Escapes that do not decode to valid UTF-16 (for example a lone
                // surrogate) cannot be inspected safely. Leave the call unchanged
                // for the tool parser's own validation.
                return new(argumentsJson, [], null, []);
            }
        }
    }

    private static ArgumentsResult NormalizeObject(
        string toolName, ToolSchema schema, string argumentsJson, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return Rejected(argumentsJson, NonObjectError(toolName, schema, root));
        if (FindDuplicate(root, "$") is { } duplicate)
            return Rejected(argumentsJson,
                $"{toolName} arguments repeat property '{TextBounds.BoundDiagnostic(duplicate.Name, 100)}'" +
                (duplicate.Path == "$" ? "" : $" inside {TextBounds.BoundDiagnostic(duplicate.Path, 200)}") +
                ", so no tool ran. Send each property once.");

        var present = root.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        var renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        var unknown = new List<string>();
        foreach (var property in root.EnumerateObject())
        {
            if (schema.Properties.ContainsKey(property.Name)) continue;
            if (schema.Aliases.TryGetValue(property.Name, out var canonical))
            {
                if (present.Contains(canonical))
                    return Rejected(argumentsJson, AliasConflict(toolName, property.Name, canonical));
                var other = renamed.FirstOrDefault(entry => entry.Value == canonical).Key;
                if (other is not null)
                    return Rejected(argumentsJson, AliasConflict(toolName, property.Name, canonical, other));
                renamed[property.Name] = canonical;
                continue;
            }
            if (schema.Closed) unknown.Add(property.Name);
        }

        var corrections = new List<string>();
        var replacements = new Dictionary<string, Action<Utf8JsonWriter>>(StringComparer.Ordinal);
        var omitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            var name = renamed.GetValueOrDefault(property.Name, property.Name);
            if (renamed.ContainsKey(property.Name))
                corrections.Add($"property '{name}' (not '{TextBounds.BoundDiagnostic(property.Name, 100)}')");
            if (!schema.Properties.TryGetValue(name, out var parameter)) continue;
            // An explicit null for an optional property whose schema has no null type
            // can only mean "not provided"; required properties still fail in the parser.
            if (property.Value.ValueKind == JsonValueKind.Null && parameter.Types.Count > 0
                && !parameter.Types.Contains("null") && !schema.Required.Contains(name))
            {
                omitted.Add(property.Name);
                corrections.Add($"no '{name}' when you have no value (not null)");
                continue;
            }
            if (CorrectValue(parameter, property.Value, corrections) is { } replacement)
                replacements[property.Name] = replacement;
        }

        if (corrections.Count == 0)
            return new(argumentsJson, [], null, unknown);

        var buffer = new ArrayBufferWriter<byte>(argumentsJson.Length + 16);
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject())
            {
                if (omitted.Contains(property.Name)) continue;
                writer.WritePropertyName(renamed.GetValueOrDefault(property.Name, property.Name));
                if (replacements.TryGetValue(property.Name, out var replacement)) replacement(writer);
                else writer.WriteRawValue(property.Value.GetRawText(), skipInputValidation: true);
            }
            writer.WriteEndObject();
        }
        return new(Encoding.UTF8.GetString(buffer.WrittenSpan), corrections, null, unknown);
    }

    // A tool parser rejected arguments that included undeclared properties. Keep
    // its message and add the precise replacement or the accepted names.
    internal static string ExplainRejection(
        string toolName, ToolSchema schema, ArgumentsResult arguments, string parserError)
    {
        if (arguments.UnknownProperties.Count == 0) return parserError;
        var present = PresentNames(arguments.ArgumentsJson);
        var builder = new StringBuilder(parserError.TrimEnd());
        foreach (var unknown in arguments.UnknownProperties.Take(MaxReportedUnknownProperties))
        {
            var quoted = TextBounds.BoundDiagnostic(unknown, 100);
            var closest = ClosestProperty(unknown, schema);
            if (closest is null)
            {
                // The tool's own message usually names the property already.
                if (!parserError.Contains($"'{quoted}'", StringComparison.Ordinal))
                    builder.Append(' ').Append($"{toolName} has no '{quoted}' property.");
                continue;
            }
            builder.Append(' ').Append(present.Contains(closest)
                ? $"Remove '{quoted}'; '{closest}' is already set."
                : $"Use '{closest}' instead of '{quoted}'.");
        }
        // Action-style tools already list the fields their action accepts; a long
        // whole-schema list would only bury that.
        if (!parserError.Contains("accepted ", StringComparison.OrdinalIgnoreCase)
            && !parserError.Contains("Supported properties:", StringComparison.Ordinal)
            && schema.PropertyOrder.Count <= MaxListedProperties)
            builder.Append(" Accepted properties: ").Append(string.Join(", ", schema.PropertyOrder)).Append('.');
        return builder.ToString();
    }

    internal static string? Note(IReadOnlyList<string> corrections) => corrections.Count == 0
        ? null
        : "Harness corrected this call before running it. Next time send: " + string.Join("; ", corrections) + ".";

    // The model-facing projection of a corrected call's result. A JSON-object
    // result gains one "harness_note" property so result parsers keep working;
    // any other text gains one trailing line. Deterministic for replay.
    internal static string WithNote(string content, string note, string property = NoteProperty)
    {
        try
        {
            using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            if (property != NoteProperty && (document.RootElement.ValueKind != JsonValueKind.Object
                || document.RootElement.TryGetProperty(property, out _)))
                return content;
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && !document.RootElement.TryGetProperty(property, out _))
            {
                var end = content.TrimEnd(' ', '\t', '\r', '\n').Length - 1;
                if (end >= 0 && content[end] == '}')
                {
                    var separator = document.RootElement.EnumerateObject().Any() ? "," : "";
                    return content[..end] + separator + "\"" + property + "\":"
                        + ModelInputJson.Serialize(note) + content[end..];
                }
            }
        }
        catch (JsonException)
        {
            if (property != NoteProperty && content.AsSpan().TrimStart() is var trimmed
                && !trimmed.IsEmpty && trimmed[0] is '{' or '[')
                return content;
        }
        return content + "\n\n[" + note + "]";
    }

    private static Action<Utf8JsonWriter>? CorrectValue(Parameter parameter, JsonElement value, List<string> corrections)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (!parameter.Types.Contains("string") && parameter.Types.Count > 0)
            {
                if (parameter.Types.Contains("boolean") && text is "true" or "false")
                {
                    var flag = text == "true";
                    corrections.Add($"{parameter.Name} as JSON {text} (not the string \"{text}\")");
                    return writer => writer.WriteBooleanValue(flag);
                }
                var integral = IsCanonicalInteger(text);
                if ((integral && (parameter.Types.Contains("integer") || parameter.Types.Contains("number")))
                    || (parameter.Types.Contains("number") && IsJsonNumber(text)))
                {
                    corrections.Add($"{parameter.Name} as JSON {Quote(text, false)} (not the string {Quote(text, true)})");
                    return writer => writer.WriteRawValue(text, skipInputValidation: false);
                }
                return null;
            }
            if (parameter.StringEnum is { } values && FoldEnum(text, values) is { } canonical)
            {
                corrections.Add($"{parameter.Name} {Quote(canonical, true)} (not {Quote(text, true)})");
                return writer => writer.WriteStringValue(canonical);
            }
            return null;
        }

        if (value.ValueKind != JsonValueKind.Array || parameter.ItemStringEnum is not { } itemValues) return null;
        var items = value.EnumerateArray().ToArray();
        var folded = new string?[items.Length];
        var changed = false;
        for (var index = 0; index < items.Length; index++)
        {
            if (items[index].ValueKind != JsonValueKind.String) continue;
            var text = items[index].GetString()!;
            if (FoldEnum(text, itemValues) is not { } canonical) continue;
            folded[index] = canonical;
            changed = true;
            corrections.Add($"{parameter.Name} item {Quote(canonical, true)} (not {Quote(text, true)})");
        }
        if (!changed) return null;
        return writer =>
        {
            writer.WriteStartArray();
            for (var index = 0; index < items.Length; index++)
            {
                if (folded[index] is { } canonical) writer.WriteStringValue(canonical);
                else writer.WriteRawValue(items[index].GetRawText(), skipInputValidation: true);
            }
            writer.WriteEndArray();
        };
    }

    private static string? FoldEnum(string text, IReadOnlyList<string> values)
    {
        if (values.Contains(text, StringComparer.Ordinal)) return null;
        var trimmed = text.Trim();
        string? match = null;
        foreach (var candidate in values)
        {
            if (!string.Equals(candidate, trimmed, StringComparison.OrdinalIgnoreCase)) continue;
            if (match is not null) return null;
            match = candidate;
        }
        return match;
    }

    private static string Quote(string value, bool asString)
    {
        var bounded = TextBounds.BoundDiagnostic(value, MaxQuotedValueLength);
        if (bounded.Length < value.Length) bounded += "…";
        return asString ? ModelInputJson.Serialize(bounded) : bounded;
    }

    // -?(0|[1-9][0-9]*), excluding "-0": the canonical text of a JSON integer.
    private static bool IsCanonicalInteger(string text)
    {
        var index = text.StartsWith('-') ? 1 : 0;
        if (index == text.Length) return false;
        if (text[index] == '0') return text.Length == 1;
        for (; index < text.Length; index++)
            if (text[index] is < '0' or > '9') return false;
        return true;
    }

    // RFC 8259 number grammar, without surrounding whitespace.
    private static bool IsJsonNumber(string text)
    {
        var index = 0;
        if (index < text.Length && text[index] == '-') index++;
        if (index == text.Length) return false;
        if (text[index] == '0') index++;
        else if (text[index] is >= '1' and <= '9') while (index < text.Length && char.IsAsciiDigit(text[index])) index++;
        else return false;
        if (index < text.Length && text[index] == '.')
        {
            var start = ++index;
            while (index < text.Length && char.IsAsciiDigit(text[index])) index++;
            if (index == start) return false;
        }
        if (index < text.Length && text[index] is 'e' or 'E')
        {
            index++;
            if (index < text.Length && text[index] is '+' or '-') index++;
            var start = index;
            while (index < text.Length && char.IsAsciiDigit(text[index])) index++;
            if (index == start) return false;
        }
        return index == text.Length;
    }

    private static void CollectTypes(JsonElement schema, HashSet<string> types)
    {
        if (schema.ValueKind != JsonValueKind.Object) return;
        if (schema.TryGetProperty("type", out var type))
        {
            if (type.ValueKind == JsonValueKind.String) types.Add(type.GetString()!);
            else if (type.ValueKind == JsonValueKind.Array)
                foreach (var item in type.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String) types.Add(item.GetString()!);
        }
        foreach (var keyword in (string[])["anyOf", "oneOf"])
            if (schema.TryGetProperty(keyword, out var branches) && branches.ValueKind == JsonValueKind.Array)
                foreach (var branch in branches.EnumerateArray()) CollectTypes(branch, types);
    }

    // A string enum restricts a value only when it is declared at this level or
    // by every union branch; a branch admitting free strings disables folding.
    private static IReadOnlyList<string>? StringEnum(JsonElement schema)
    {
        if (schema.TryGetProperty("enum", out var values) && values.ValueKind == JsonValueKind.Array)
            return StringValues(values);
        foreach (var keyword in (string[])["anyOf", "oneOf"])
        {
            if (!schema.TryGetProperty(keyword, out var branches) || branches.ValueKind != JsonValueKind.Array) continue;
            var union = new List<string>();
            foreach (var branch in branches.EnumerateArray())
            {
                if (branch.ValueKind != JsonValueKind.Object
                    || !branch.TryGetProperty("enum", out var branchValues)
                    || branchValues.ValueKind != JsonValueKind.Array) return null;
                union.AddRange(StringValues(branchValues));
            }
            return union.Count == 0 ? null : union;
        }
        return null;

        static IReadOnlyList<string> StringValues(JsonElement array) => array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).ToArray();
    }

    private static (string Name, string Path)? FindDuplicate(JsonElement element, string path)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) return (property.Name, path);
                if (FindDuplicate(property.Value, path + "." + property.Name) is { } nested) return nested;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
                if (FindDuplicate(item, $"{path}[{index++}]") is { } nested) return nested;
        }
        return null;
    }

    private static string InvalidJsonError(string toolName, ToolSchema schema, string argumentsJson, JsonException exception)
    {
        var bytes = Encoding.UTF8.GetBytes(argumentsJson);
        if (bytes.Length == 0 || argumentsJson.Trim().Length == 0)
            return $"{toolName} arguments were empty, so no tool ran. Send one JSON object. {RequiredSummary(schema)}";
        if (IsIncompletePrefix(bytes))
            return $"{toolName} arguments ended after {bytes.Length} bytes before the JSON was complete, so no tool ran; " +
                   "the call text was probably cut off. Resend one complete JSON object, splitting long content " +
                   $"across smaller calls. {RequiredSummary(schema)}";
        var reason = exception.Message;
        var cut = reason.IndexOf(" Path:", StringComparison.Ordinal);
        if (cut < 0) cut = reason.IndexOf(" LineNumber:", StringComparison.Ordinal);
        var detail = cut > 0 ? reason[..cut] : reason;
        var position = exception.BytePositionInLine is { } byteInLine
            ? $" at line {(exception.LineNumber ?? 0) + 1}, byte {byteInLine + 1}"
            : "";
        return $"{toolName} arguments were not valid JSON ({TextBounds.BoundDiagnostic(detail.TrimEnd('.'), 160)}{position}), " +
               $"so no tool ran. Send one JSON object with properly quoted and escaped strings. {RequiredSummary(schema)}";
    }

    private static string NonObjectError(string toolName, ToolSchema schema, JsonElement root)
    {
        var kind = root.ValueKind switch
        {
            JsonValueKind.Array => "an array",
            JsonValueKind.String => "a string",
            JsonValueKind.Number => "a number",
            JsonValueKind.True or JsonValueKind.False => "a boolean",
            _ => "null"
        };
        var quotedObject = false;
        if (root.ValueKind == JsonValueKind.String)
        {
            try
            {
                using var inner = JsonDocument.Parse(root.GetString()!, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
                quotedObject = inner.RootElement.ValueKind == JsonValueKind.Object;
            }
            catch (JsonException)
            {
            }
        }
        return $"{toolName} arguments must be one JSON object, not {kind}, so no tool ran." +
               (quotedObject ? " The string contained a JSON object; send that object itself, not a quoted string." : "") +
               $" {RequiredSummary(schema)}";
    }

    private static string RequiredSummary(ToolSchema schema)
    {
        if (schema.Required.Count == 0) return "Send {} when no optional property is needed.";
        return "Required: " + string.Join(", ", schema.Required.Select(name =>
            schema.Properties.TryGetValue(name, out var parameter) && parameter.Types.Count > 0
                ? $"{name} ({string.Join("|", parameter.Types.Order(StringComparer.Ordinal))})"
                : name)) + ".";
    }

    // True when the bytes are a valid but unfinished JSON prefix: the reader
    // needs more input rather than reporting a syntax error.
    private static bool IsIncompletePrefix(byte[] bytes)
    {
        var reader = new Utf8JsonReader(bytes, isFinalBlock: false,
            new JsonReaderState(new JsonReaderOptions { MaxDepth = MaxJsonDepth }));
        try
        {
            while (reader.Read())
            {
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return reader.CurrentDepth > 0 || reader.BytesConsumed < bytes.Length;
    }

    private static string AliasConflict(string toolName, string alias, string canonical, string? otherAlias = null) =>
        otherAlias is null
            ? $"{toolName} arguments contain both '{alias}' and '{canonical}' for the same setting, so no tool ran. Send only '{canonical}'."
            : $"{toolName} arguments contain both '{otherAlias}' and '{alias}' for '{canonical}', so no tool ran. Send only '{canonical}'.";

    private static ArgumentsResult Rejected(string argumentsJson, string error) => new(argumentsJson, [], error, []);

    private static HashSet<string> PresentNames(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal)
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // A unique advertised property that contains (or is contained in) the
    // unknown name, else the unique one within a small edit distance.
    private static string? ClosestProperty(string unknown, ToolSchema schema)
    {
        var lowered = unknown.ToLowerInvariant();
        var scored = schema.PropertyOrder
            .Select(name => (Name: name, Distance: Levenshtein(lowered, name),
                Contains: Math.Min(lowered.Length, name.Length) >= 4
                          && (lowered.Contains(name, StringComparison.Ordinal) || name.Contains(lowered, StringComparison.Ordinal))))
            .Where(item => item.Contains || item.Distance <= Math.Max(2, Math.Min(lowered.Length, item.Name.Length) / 3))
            .OrderBy(item => item.Distance).ThenBy(item => item.Name, StringComparer.Ordinal).ToArray();
        if (scored.Length == 0) return null;
        return scored.Length > 1 && scored[1].Distance == scored[0].Distance ? null : scored[0].Name;
    }

    private static IReadOnlyList<string> Suggestions(string name, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        var lowered = name.ToLowerInvariant();
        var tokens = AlphanumericTokens(lowered);
        var collapsed = string.Concat(tokens);
        return advertised
            .Select(tool =>
            {
                var toolTokens = AlphanumericTokens(tool.Name);
                var shared = toolTokens.Count(token => tokens.Any(candidate => EquivalentToken(candidate, token)));
                return (tool.Name, Shared: shared, Unmatched: toolTokens.Length - shared,
                    Distance: Levenshtein(collapsed, string.Concat(toolTokens)));
            })
            .Where(item => item.Shared > 0 || item.Distance <= Math.Max(2, item.Name.Length / 3))
            .OrderByDescending(item => item.Shared).ThenBy(item => item.Unmatched).ThenBy(item => item.Distance)
            .ThenBy(item => item.Name, StringComparer.Ordinal)
            .Take(MaxSuggestions).Select(item => item.Name).ToArray();
    }

    // "exec_background" names exec plus one of its boolean flags.
    private static string? ParameterHint(string name, IReadOnlyList<HarnessToolDefinition> advertised)
    {
        if (SeparatorTokens(name) is not { } tokens) return null;
        foreach (var tool in advertised)
        {
            if (SeparatorTokens(tool.Name) is not { } toolTokens || toolTokens.Length >= tokens.Length
                || !toolTokens.Zip(tokens).All(pair => EquivalentToken(pair.First, pair.Second))) continue;
            var rest = string.Join('_', tokens.Skip(toolTokens.Length));
            var schema = ForegroundSchemas.GetValueOrDefault(tool.Name);
            var flag = schema?.Properties.Values.FirstOrDefault(parameter =>
                parameter.Types.Count == 1 && parameter.Types.Contains("boolean")
                && (parameter.Name == rest || EquivalentToken(parameter.Name, rest)));
            if (flag is not null)
                return $"To use {tool.Name} with {flag.Name} enabled, call '{tool.Name}' with \"{flag.Name}\": true.";
        }
        return null;
    }

    // Case-folded tokens split on '_' or '-' only; null when a token is empty.
    private static string[]? SeparatorTokens(string name)
    {
        var tokens = name.ToLowerInvariant().Split('_', '-');
        return tokens.Any(token => token.Length == 0) ? null : tokens;
    }

    private static string[] AlphanumericTokens(string name)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var character in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(character)) current.Append(character);
            else if (current.Length > 0)
            {
                tokens.Add(current.ToString());
                current.Clear();
            }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens.ToArray();
    }

    // Equal, or a regular English plural/singular pair (s, es, ies/y).
    private static bool EquivalentToken(string left, string right)
    {
        if (left == right) return true;
        if (left.Length < right.Length) (left, right) = (right, left);
        return left == right + "s" || left == right + "es"
            || (left.EndsWith("ies", StringComparison.Ordinal) && right.EndsWith('y')
                && left.AsSpan(0, left.Length - 3).SequenceEqual(right.AsSpan(0, right.Length - 1)));
    }

    private static int Levenshtein(string left, string right)
    {
        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var column = 0; column <= right.Length; column++) previous[column] = column;
        for (var row = 1; row <= left.Length; row++)
        {
            current[0] = row;
            for (var column = 1; column <= right.Length; column++)
                current[column] = Math.Min(Math.Min(current[column - 1] + 1, previous[column] + 1),
                    previous[column - 1] + (left[row - 1] == right[column - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }

    private static IReadOnlyDictionary<string, ToolSchema> CompileForeground()
    {
        var violations = ToolArgumentAliases.Validate(HarnessToolCatalog.KnownTools, ToolArgumentAliases.ByTool);
        if (violations.Count > 0)
            throw new InvalidOperationException("Invalid tool argument aliases: " + string.Join(" ", violations));
        return HarnessToolCatalog.KnownTools.ToDictionary(tool => tool.Name,
            tool => Compile(tool.InputSchema, ToolArgumentAliases.For(tool.Name)), StringComparer.Ordinal);
    }
}

// A foreground call that ran in a corrected form. ReceivedName/ReceivedArgumentsJson
// are the provider's originals when they differ from the executed call (null when
// unchanged); they are what replay, compaction and provider translation present.
// Note is the one-line correction notice appended to the model-facing result.
internal sealed record ToolCallCorrection(string? ReceivedName, string? ReceivedArgumentsJson, string Note);
