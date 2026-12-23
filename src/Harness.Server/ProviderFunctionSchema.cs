using System.Text.Json;
using System.Text.Json.Nodes;

// Keeps constraints that a provider's grammar mishandles as model guidance: they move into descriptions.
internal static class ProviderFunctionSchema
{
    // The string formats that xgrammar enforces.
    private static readonly string[] Formats = ["email", "date", "time", "date-time", "duration", "ipv4", "ipv6", "hostname", "uuid",
        "uri", "uri-reference", "uri-template", "json-pointer", "relative-json-pointer"];

    // Compile private function definitions once at startup. xgrammar 0.2.4 lowers string
    // length assertions to a character class that forbids JSON escapes; Harness receipt
    // validators and response budgets still enforce those bounds.
    internal static HarnessFunctionDefinition Create(string name, string description, JsonElement parameters)
    {
        var schema = JsonNode.Parse(parameters.GetRawText())!.AsObject();
        Lower(schema, DescribeLength);
        return new(name, description, JsonSerializer.SerializeToElement(schema));
    }

    /// <summary>
    /// An MCP tool's schema as models get it. vLLM answers a whole request with HTTP 400 when one tool uses what its
    /// grammar cannot enforce (has_xgrammar_unsupported_json_features), so such a constraint moves into the description
    /// beside it. The MCP server still checks it.
    /// </summary>
    internal static JsonElement ForMcp(string inputSchema)
    {
        var schema = JsonNode.Parse(inputSchema)!.AsObject();
        Lower(schema, DescribeUnenforceable);
        return JsonSerializer.SerializeToElement(schema);
    }

    private static void DescribeUnenforceable(JsonObject schema)
    {
        var types = schema["type"] is JsonArray several ? several.Select(Text).ToArray() : [Text(schema["type"])];
        if (types.Contains("string"))
        {
            if (!Formats.Contains(Text(schema["format"]))) Move("format");
            if (schema.ContainsKey("pattern") || schema.ContainsKey("format")) DescribeLength(schema);
        }
        if (types.Contains("integer") || types.Contains("number")) Move("multipleOf");
        if (types.Contains("array")) Move("uniqueItems", "contains", "minContains", "maxContains");
        if (types.Contains("object"))
        {
            // Closed without its patterns, the object would admit none of the names they allow.
            if (schema.ContainsKey("patternProperties")) Move("additionalProperties");
            Move("propertyNames", "patternProperties");
        }
        if (schema["allOf"] is JsonArray { Count: > 1 }) Move("allOf");

        void Move(params ReadOnlySpan<string> keywords)
        {
            foreach (var keyword in keywords)
                if (schema.Remove(keyword, out var value)) Describe(schema, $"{keyword}: {value?.ToJsonString(ModelInputJson.Options) ?? "null"}.");
        }
    }

    // Moves a string's length bounds into its description.
    private static void DescribeLength(JsonObject schema)
    {
        schema.Remove("minLength", out var minimum);
        schema.Remove("maxLength", out var maximum);
        if (minimum is null && maximum is null) return;
        Describe(schema, minimum is not null && maximum is not null
            ? $"Length: {minimum.ToJsonString()} to {maximum.ToJsonString()} Unicode characters."
            : minimum is not null ? $"At least {minimum.ToJsonString()} Unicode characters."
            : $"At most {maximum!.ToJsonString()} Unicode characters.");
    }

    private static void Describe(JsonObject schema, string constraint) =>
        schema["description"] = Text(schema["description"]) is { Length: > 0 } description ? description + " " + constraint : constraint;

    private static string? Text(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    private static void Lower(JsonObject schema, Action<JsonObject> describe)
    {
        describe(schema);

        // Traverse schema positions only: enum/const/default/example values are data,
        // and property names can themselves be named minLength or maxLength.
        foreach (var keyword in new[] { "properties", "patternProperties", "$defs", "definitions", "dependentSchemas", "dependencies" })
            if (schema[keyword] is JsonObject map)
                foreach (var entry in map)
                    if (entry.Value is JsonObject child) Lower(child, describe);
        foreach (var keyword in new[] { "items", "additionalItems", "prefixItems", "allOf", "anyOf", "oneOf",
            "additionalProperties", "unevaluatedProperties", "propertyNames", "contains", "unevaluatedItems", "not", "if", "then", "else" })
        {
            if (schema[keyword] is JsonObject child) Lower(child, describe);
            else if (schema[keyword] is JsonArray children)
                foreach (var entry in children)
                    if (entry is JsonObject item) Lower(item, describe);
        }
    }
}
