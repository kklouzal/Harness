using System.Text.Json;
using System.Text.Json.Nodes;

// Compile private function definitions once at startup. xgrammar 0.2.4 lowers string
// length assertions to a character class that forbids JSON escapes. Keep those bounds
// as model guidance; Harness receipt validators and response budgets still enforce them.
internal static class ProviderFunctionSchema
{
    internal static HarnessFunctionDefinition Create(string name, string description, JsonElement parameters)
    {
        var schema = JsonNode.Parse(parameters.GetRawText())!.AsObject();
        Lower(schema);
        return new(name, description, JsonSerializer.SerializeToElement(schema));
    }

    /// <summary>Moves a string's length bounds into its description.</summary>
    internal static void DescribeLength(JsonObject schema)
    {
        var minimum = schema["minLength"]?.ToJsonString();
        var maximum = schema["maxLength"]?.ToJsonString();
        if (minimum is null && maximum is null) return;
        schema.Remove("minLength");
        schema.Remove("maxLength");
        var bound = minimum is not null && maximum is not null
            ? $"Length: {minimum} to {maximum} Unicode characters."
            : minimum is not null ? $"At least {minimum} Unicode characters." : $"At most {maximum} Unicode characters.";
        var description = schema["description"] is { } text && text.GetValueKind() == JsonValueKind.String ? text.GetValue<string>() : null;
        schema["description"] = string.IsNullOrEmpty(description) ? bound : description + " " + bound;
    }

    private static void Lower(JsonObject schema)
    {
        DescribeLength(schema);

        // Traverse schema positions only: enum/const/default/example values are data,
        // and property names can themselves be named minLength or maxLength.
        foreach (var keyword in new[] { "properties", "patternProperties", "$defs", "definitions", "dependentSchemas", "dependencies" })
            if (schema[keyword] is JsonObject map)
                foreach (var entry in map)
                    if (entry.Value is JsonObject child) Lower(child);
        foreach (var keyword in new[] { "items", "additionalItems", "prefixItems", "allOf", "anyOf", "oneOf",
            "additionalProperties", "unevaluatedProperties", "propertyNames", "contains", "unevaluatedItems", "not", "if", "then", "else" })
        {
            if (schema[keyword] is JsonObject child) Lower(child);
            else if (schema[keyword] is JsonArray children)
                foreach (var entry in children)
                    if (entry is JsonObject item) Lower(item);
        }
    }
}
