using System.Text.Json;

/// <summary>
/// What a run does about tool calls that cannot run. Each is answered with what was wrong; from the third reply in a row on the
/// answer also shows the model what a correct call looks like. The run goes on: only a model that sends nothing but such calls
/// ten replies in a row ends it.
/// </summary>
internal static class BadToolCalls
{
    internal const int PlainFrom = 3;
    internal const int Limit = 10;
    // For a call cut at the output limit.
    internal const string WriteLess = "Write much less in one call: create a long file with its first part only, and add the rest in further calls.";
    private const int MaxExampleLength = 600;
    private const int MaxExampleDepth = 4;

    // Added to the error of a structured call. The same text every time, so that repeated mistakes cost the same.
    internal static string Plainly(string error, HarnessToolCall call, HarnessToolDefinition? tool)
    {
        var advice = call.CutByOutputLimit || call.OversizedArgumentBytes is not null
            ? " None of your last tool calls could run. " + WriteLess
            : tool is null
                ? " None of your last tool calls could run. Do not guess a tool's name: take one from your list of tools, or answer without a tool."
                : " None of your last tool calls could run, so do not send the same call again." +
                  (Example(tool) is { } example ? $" A correct call to {tool.Name} has arguments like {example}, with your own values in place of those in angle brackets." : "") +
                  " If you cannot make the call, say so in your answer.";
        return TextBounds.Truncate(error, ExecTool.MaxErrorLength - advice.Length) + advice;
    }

    internal static string LimitMessage(string providerLabel, string lastProblem) =>
        $"{providerLabel} sent only tool calls that cannot run, {Limit} replies in a row. Harness ran none of them, told the model each time " +
        $"what was wrong, and stopped. The last problem: {TextBounds.Truncate(lastProblem, 400)} " +
        "Send a message to go on. If it happens again, check this model's chat template and its server's tool-call parser.";

    // The arguments of a correct call: every required property with a value of its type, and nothing else.
    internal static string? Example(HarnessToolDefinition tool)
    {
        var example = ModelInputJson.Serialize(Value(tool.InputSchema, "value", 0) as Dictionary<string, object?> ?? []);
        return example.Length <= MaxExampleLength ? example : null;
    }

    private static object? Value(JsonElement schema, string name, int depth)
    {
        if (schema.ValueKind != JsonValueKind.Object || depth > MaxExampleDepth) return $"<{name}>";
        if (schema.TryGetProperty("const", out var only)) return only;
        if (schema.TryGetProperty("enum", out var choices) && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            return choices[0];
        foreach (var union in (ReadOnlySpan<string>)["anyOf", "oneOf"])
            if (schema.TryGetProperty(union, out var branches) && branches.ValueKind == JsonValueKind.Array && !schema.TryGetProperty("properties", out _))
                return branches.EnumerateArray().Where(branch => Type(branch) != "null").Select(branch => Value(branch, name, depth + 1)).FirstOrDefault();
        switch (Type(schema))
        {
            case "object":
                var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array
                    && schema.TryGetProperty("properties", out var declared) && declared.ValueKind == JsonValueKind.Object)
                    foreach (var property in required.EnumerateArray())
                        if (property.ValueKind == JsonValueKind.String && property.GetString() is { } key && declared.TryGetProperty(key, out var value))
                            properties[key] = Value(value, key, depth + 1);
                return properties;
            case "array":
                return schema.TryGetProperty("items", out var items) ? new[] { Value(items, name, depth + 1) } : [];
            case "integer" or "number":
                return schema.TryGetProperty("minimum", out var minimum) && minimum.ValueKind == JsonValueKind.Number ? minimum : 1;
            case "boolean":
                return true;
            case "null":
                return null;
            default:
                return $"<{name}>";
        }
    }

    private static string? Type(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object) return null;
        if (!schema.TryGetProperty("type", out var type)) return schema.TryGetProperty("properties", out _) ? "object" : null;
        return type.ValueKind switch
        {
            JsonValueKind.String => type.GetString(),
            JsonValueKind.Array => type.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()).FirstOrDefault(item => item != "null"),
            _ => null
        };
    }
}

/// <summary>Replies in a row whose tool calls could all not run. A reply counts once, however many calls it has, and a valid call
/// starts the count again.</summary>
internal sealed class BadToolCallStreak(int count = 0)
{
    private string? _bad;
    private string? _valid;

    internal int Count { get; private set; } = count;
    internal bool Plain => Count >= BadToolCalls.PlainFrom;
    internal bool Exhausted => Count >= BadToolCalls.Limit;

    /// <param name="reply">The same for the calls of one reply; null when the provider does not tell.</param>
    internal void Observe(string? reply, bool valid)
    {
        if (valid)
        {
            Count = 0;
            _valid = reply;
        }
        else if (reply is null || reply != _bad && reply != _valid)
        {
            Count++;
            _bad = reply;
        }
    }
}
