using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Makes an MCP tool's <c>inputSchema</c> safe to advertise (docs/mcp.md#schemas). The result is
/// an object schema in which every top-level parameter has exactly one JSON <c>type</c> (the XML
/// tool-call parsers type arguments only from it), local <c>#/$defs</c> and <c>#/definitions</c>
/// references are inlined to a bounded depth, and identifiers, comments and definition tables are
/// removed. Anything that cannot be made safe — a remote or recursive reference, a top-level
/// composition, a parameter whose type cannot be inferred, an oversized or too deeply nested
/// schema — is a diagnostic, and the tool is then never advertised. Values (enum, const, default,
/// examples) are data and are never rewritten.
/// </summary>
internal static class McpSchemaNormalizer
{
    internal const int MaxRawSchemaBytes = 256 * 1024;
    internal const int MaxNormalizedSchemaBytes = 64 * 1024;
    internal const int MaxDepth = 32;
    internal const int MaxReferenceDepth = 8;
    internal const int MaxProperties = 200;
    private static readonly string[] JsonTypes = ["string", "number", "integer", "boolean", "object", "array", "null"];
    private static readonly string[] RemovedKeywords = ["$schema", "$id", "$anchor", "$comment", "$vocabulary", "$defs", "definitions"];
    private static readonly string[] UnsupportedKeywords = ["$dynamicRef", "$recursiveRef", "$dynamicAnchor", "$recursiveAnchor"];
    private static readonly string[] TopLevelCompositions = ["anyOf", "oneOf", "allOf", "not", "if", "then", "else"];
    private static readonly string[] MapKeywords = ["properties", "patternProperties", "dependentSchemas"];
    private static readonly string[] SchemaKeywords = ["items", "additionalItems", "additionalProperties", "unevaluatedProperties",
        "unevaluatedItems", "propertyNames", "contains", "not", "if", "then", "else"];
    private static readonly string[] ArrayKeywords = ["prefixItems", "allOf", "anyOf", "oneOf"];

    internal sealed record Result(JsonElement? Schema, string? Error);

    internal static Result Normalize(JsonElement inputSchema)
    {
        if (inputSchema.ValueKind != JsonValueKind.Object) return Fail("inputSchema must be a JSON object");
        var raw = inputSchema.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) > MaxRawSchemaBytes)
            return Fail($"inputSchema exceeds {MaxRawSchemaBytes / 1024} KiB");
        JsonObject root;
        try { root = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { MaxDepth = 256 })!.AsObject(); }
        catch (JsonException) { return Fail("inputSchema is nested too deeply"); }
        try
        {
            var definitions = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var table in new[] { "$defs", "definitions" })
                if (root[table] is JsonObject map)
                    foreach (var entry in map)
                        definitions[$"#/{table}/{Escape(entry.Key)}"] = entry.Value;
            var resolved = Resolve(root, definitions, [], 0)!.AsObject();
            NormalizeTopLevel(resolved);
            // A reference under a keyword outside the walked schema positions (for example
            // the legacy 'dependencies') would dangle once the definition tables are gone.
            if (ContainsReference(resolved)) throw new SchemaException("a '$ref' outside supported schema positions");
            var normalized = JsonSerializer.SerializeToElement(resolved);
            if (Encoding.UTF8.GetByteCount(normalized.GetRawText()) > MaxNormalizedSchemaBytes)
                return Fail($"the normalized inputSchema exceeds {MaxNormalizedSchemaBytes / 1024} KiB");
            return new(normalized, null);
        }
        catch (SchemaException failure) { return Fail(failure.Message); }
    }

    private static Result Fail(string error) => new(null, "Schema not advertisable: " + error + ".");

    // Inlines local references and removes identifiers, walking schema positions only.
    private static JsonNode? Resolve(JsonNode? node, IReadOnlyDictionary<string, JsonNode?> definitions,
        List<string> referenceStack, int depth)
    {
        if (depth > MaxDepth) throw new SchemaException($"nesting exceeds {MaxDepth} levels");
        if (node is not JsonObject schema) return node?.DeepClone();
        foreach (var keyword in UnsupportedKeywords)
            if (schema.ContainsKey(keyword)) throw new SchemaException($"'{keyword}' is not supported");
        if (schema["$ref"] is { } referenceNode)
        {
            if (referenceNode.GetValueKind() != JsonValueKind.String) throw new SchemaException("'$ref' must be a string");
            var reference = referenceNode.GetValue<string>();
            if (!reference.StartsWith('#')) throw new SchemaException($"remote reference '{Bound(reference)}' is never fetched");
            if (!definitions.TryGetValue(reference, out var target))
                throw new SchemaException($"reference '{Bound(reference)}' does not name a local $defs or definitions entry");
            if (referenceStack.Contains(reference, StringComparer.Ordinal))
                throw new SchemaException($"recursive reference '{Bound(reference)}' cannot be inlined");
            if (referenceStack.Count >= MaxReferenceDepth)
                throw new SchemaException($"references nest deeper than {MaxReferenceDepth} levels");
            referenceStack.Add(reference);
            var inlined = Resolve(target, definitions, referenceStack, depth + 1);
            referenceStack.RemoveAt(referenceStack.Count - 1);
            if (inlined is not JsonObject merged)
                throw new SchemaException($"reference '{Bound(reference)}' is not an object schema");
            // Sibling keywords apply together with the referenced schema; the sibling wins
            // for annotations such as description.
            foreach (var (keyword, value) in schema)
                if (keyword != "$ref") merged[keyword] = Resolve(value, definitions, referenceStack, depth + 1);
            return Strip(merged);
        }
        var copy = new JsonObject();
        foreach (var (keyword, value) in schema)
        {
            if (RemovedKeywords.Contains(keyword, StringComparer.Ordinal)) continue;
            copy[keyword] = MapKeywords.Contains(keyword, StringComparer.Ordinal) && value is JsonObject map
                ? ResolveMap(map, definitions, referenceStack, depth)
                : SchemaKeywords.Contains(keyword, StringComparer.Ordinal) && value is JsonObject child
                    ? Resolve(child, definitions, referenceStack, depth + 1)
                    : ArrayKeywords.Contains(keyword, StringComparer.Ordinal) && value is JsonArray children
                        ? new JsonArray(children.Select(item => Resolve(item, definitions, referenceStack, depth + 1)).ToArray())
                        : keyword == "items" && value is JsonArray tuple
                            ? new JsonArray(tuple.Select(item => Resolve(item, definitions, referenceStack, depth + 1)).ToArray())
                            : value?.DeepClone();
        }
        return copy;
    }

    private static bool ContainsReference(JsonNode? node) => node switch
    {
        JsonObject schema => schema["$ref"]?.GetValueKind() == JsonValueKind.String || schema.Any(entry => ContainsReference(entry.Value)),
        JsonArray items => items.Any(ContainsReference),
        _ => false
    };

    private static JsonObject ResolveMap(JsonObject map, IReadOnlyDictionary<string, JsonNode?> definitions,
        List<string> referenceStack, int depth)
    {
        var copy = new JsonObject();
        foreach (var (name, value) in map) copy[name] = Resolve(value, definitions, referenceStack, depth + 1);
        return copy;
    }

    private static JsonObject Strip(JsonObject schema)
    {
        foreach (var keyword in RemovedKeywords) schema.Remove(keyword);
        return schema;
    }

    private static void NormalizeTopLevel(JsonObject schema)
    {
        foreach (var keyword in TopLevelCompositions)
            if (schema.ContainsKey(keyword))
                throw new SchemaException($"a top-level '{keyword}' cannot be sent to strict function decoders");
        var type = schema["type"];
        if (type is null) schema["type"] = "object";
        else if (!(type.GetValueKind() == JsonValueKind.String && type.GetValue<string>() == "object")
                 && !(type is JsonArray { Count: 1 } single && single[0]?.GetValueKind() == JsonValueKind.String
                      && single[0]!.GetValue<string>() == "object"))
            throw new SchemaException("the top-level type must be 'object'");
        schema["type"] = "object";
        if (schema["properties"] is null) schema["properties"] = new JsonObject();
        if (schema["properties"] is not JsonObject properties) throw new SchemaException("'properties' must be an object");
        if (properties.Count > MaxProperties) throw new SchemaException($"more than {MaxProperties} parameters");
        foreach (var (name, value) in properties.ToArray())
        {
            if (value is not JsonObject parameter)
                throw new SchemaException($"parameter '{Bound(name)}' must be an object schema");
            var parameterType = SingleType(parameter, name, 0);
            parameter["type"] = parameterType;
            AlignBranches(parameter, parameterType, name);
        }
        if (schema["required"] is { } required
            && (required is not JsonArray names || names.Any(item => item?.GetValueKind() != JsonValueKind.String
                || !properties.ContainsKey(item.GetValue<string>()))))
            throw new SchemaException("'required' must list declared parameter names");
    }

    // Union branches must agree with the parameter's one type (the shared tool-definition rule):
    // null-only branches are dropped (an optional parameter is omitted instead), an integer branch
    // of a number parameter is widened, and a branch of another type is refused.
    private static void AlignBranches(JsonObject parameter, string type, string name)
    {
        foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
        {
            if (parameter[keyword] is not JsonArray branches) continue;
            foreach (var branch in branches.OfType<JsonObject>().ToArray())
            {
                if (branch["type"] is not { } declared) continue;
                var types = declared is JsonArray list
                    ? list.Where(item => item?.GetValueKind() == JsonValueKind.String).Select(item => item!.GetValue<string>()).ToArray()
                    : declared.GetValueKind() == JsonValueKind.String ? [declared.GetValue<string>()] : [];
                var concrete = types.Where(item => item != "null").ToArray();
                if (concrete.Length == 0) { branches.Remove(branch); continue; }
                if (concrete.All(item => item == type || type == "number" && item == "integer")) branch["type"] = type;
                else throw new SchemaException($"parameter '{Bound(name)}' has a {keyword} branch of another type than '{type}'");
            }
            if (branches.Count == 0) parameter.Remove(keyword);
        }
    }

    // Exactly one top-level type for a parameter: a declared type (null removed), or one
    // inferred from enum, const or the branches of anyOf/oneOf/allOf.
    private static string SingleType(JsonObject parameter, string name, int depth)
    {
        if (depth > MaxReferenceDepth) throw new SchemaException($"parameter '{Bound(name)}' has no inferable type");
        if (parameter["type"] is { } declared)
        {
            var types = declared switch
            {
                JsonArray list => list.Select(item => item?.GetValueKind() == JsonValueKind.String ? item.GetValue<string>() : null).ToArray(),
                _ when declared.GetValueKind() == JsonValueKind.String => [declared.GetValue<string>()],
                _ => [null]
            };
            if (types.Any(type => type is null || !JsonTypes.Contains(type, StringComparer.Ordinal)))
                throw new SchemaException($"parameter '{Bound(name)}' declares an unknown type");
            var concrete = types.OfType<string>().Where(type => type != "null").Distinct(StringComparer.Ordinal).ToArray();
            return Merge(concrete) ?? throw new SchemaException(concrete.Length == 0
                ? $"parameter '{Bound(name)}' only admits null"
                : $"parameter '{Bound(name)}' admits several types ({string.Join(", ", concrete)}) and needs exactly one");
        }
        var inferred = new List<string>();
        if (parameter["const"] is { } constant) inferred.Add(ValueType(constant));
        if (parameter["enum"] is JsonArray values)
            inferred.AddRange(values.Where(value => value is not null).Select(value => ValueType(value!)));
        foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
            if (parameter[keyword] is JsonArray branches)
                foreach (var branch in branches)
                    if (branch is JsonObject schema && !(schema["type"] is { } branchType
                            && branchType.GetValueKind() == JsonValueKind.String && branchType.GetValue<string>() == "null"))
                        inferred.Add(SingleType(schema, name, depth + 1));
        return Merge(inferred.Distinct(StringComparer.Ordinal).ToArray())
            ?? throw new SchemaException(inferred.Count == 0
                ? $"parameter '{Bound(name)}' has no type and none can be inferred from enum, const or anyOf"
                : $"parameter '{Bound(name)}' mixes types ({string.Join(", ", inferred.Distinct())}) and needs exactly one");
    }

    private static string? Merge(string[] types) => types switch
    {
        [var one] => one,
        // An integer is also a number.
        _ when types.Length == 2 && types.Contains("integer") && types.Contains("number") => "number",
        _ => null
    };

    private static string ValueType(JsonNode value) => value.GetValueKind() switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => value.AsValue().TryGetValue<long>(out _) ? "integer" : "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        _ => "null"
    };

    // JSON Pointer escaping of a definition name (RFC 6901).
    private static string Escape(string name) => name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string Bound(string text) => TextBounds.BoundDiagnostic(text, 80);

    private sealed class SchemaException(string message) : Exception(message);
}
