using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// desktop_act action spellings gemma4 keeps sending instead of the advertised ops (review/tool-tuning-20261117/ledger.md,
/// group 8), mapped to the op they can only mean before the call runs. Each is a spelling of one action, never a broader
/// effect: typed text stays the same text, a double-click stays two clicks at the same point, one pressed key stays that
/// key. A form with more than one reading is refused, naming the op to use, before any input reaches the device.
/// Applied by ToolCallNormalizer to the foreground desktop_act schema; each mapping is reported in the tool result.
/// </summary>
internal static class DesktopActionAliases
{
    private static readonly HashSet<string> KeyOps = new(StringComparer.Ordinal) { "key_chord", "key_down", "key_up", "hold" };

    internal sealed record Outcome(string ArgumentsJson, IReadOnlyList<string> Corrections, string? Error);

    internal static Outcome Apply(string argumentsJson)
    {
        JsonObject? root;
        try { root = JsonNode.Parse(argumentsJson) as JsonObject; }
        catch (JsonException) { return new(argumentsJson, [], null); }
        if (root?["actions"] is not JsonArray actions) return new(argumentsJson, [], null);
        var corrections = new List<string>();
        for (var index = 0; index < actions.Count; index++)
        {
            if (actions[index] is not JsonObject action || action["op"] is not JsonValue opValue
                || !opValue.TryGetValue<string>(out var op)) continue;
            var at = $"actions[{index}]";
            switch (op)
            {
                // "type" is a text method, so the model writes it as the op; only text makes it typing.
                case "type":
                    if (action["text"] is not JsonValue || action.ContainsKey("keys") || action.ContainsKey("key"))
                        return Refused(argumentsJson, $"{at} op 'type' is not an action: type text with op 'text' and text, or press keys with op 'key_chord' and keys.");
                    action["op"] = "text";
                    corrections.Add($"{at} op 'text' (not 'type')");
                    if (action["method"] is JsonValue method && method.TryGetValue<string>(out var spelled) && spelled == "text")
                    {
                        action["method"] = "type";
                        corrections.Add($"{at} method 'type' (not 'text')");
                    }
                    break;
                case "double_click":
                    if (action["count"] is { } count && !(count is JsonValue value && value.TryGetValue<int>(out var clicks) && clicks == 2))
                        return Refused(argumentsJson, $"{at} op 'double_click' is not an action and its count is not 2: send op 'click' with count.");
                    action["op"] = "click";
                    action["count"] = 2;
                    corrections.Add($"{at} op 'click' with count 2 (not 'double_click')");
                    break;
                case "press":
                    if (SingleKey(action) is not { } key)
                        return Refused(argumentsJson, $"{at} op 'press' is not an action: send op 'key_chord' with keys (pressed together), one action per key for a sequence, or op 'text' for text.");
                    action.Remove("key");
                    action["op"] = "key_chord";
                    action["keys"] = new JsonArray(key);
                    corrections.Add($"{at} op 'key_chord' with keys [\"{TextBounds.BoundDiagnostic(key, 40)}\"] (not 'press')");
                    break;
                default:
                    // A key op given one key as "key" rather than the keys array.
                    if (KeyOps.Contains(op) && !action.ContainsKey("keys") && action["key"] is JsonValue single
                        && single.TryGetValue<string>(out var named) && named.Length > 0)
                    {
                        action.Remove("key");
                        action["keys"] = new JsonArray(named);
                        corrections.Add($"{at} keys [\"{TextBounds.BoundDiagnostic(named, 40)}\"] (not key)");
                    }
                    break;
            }
        }
        return corrections.Count == 0 ? new(argumentsJson, [], null) : new(root.ToJsonString(ModelInputJson.Options), corrections, null);
    }

    // One key, as "key" or a one-element "keys", and nothing else that would make it text or several keys.
    private static string? SingleKey(JsonObject action)
    {
        if (action.ContainsKey("text")) return null;
        var hasKey = action["key"] is JsonValue keyValue && keyValue.TryGetValue<string>(out _);
        var hasKeys = action["keys"] is JsonArray;
        if (hasKey == hasKeys) return null;
        if (hasKey) return action["key"]!.GetValue<string>() is { Length: > 0 } key ? key : null;
        return action["keys"] is JsonArray { Count: 1 } keys && keys[0] is JsonValue only && only.TryGetValue<string>(out var name) && name.Length > 0
            ? name : null;
    }

    private static Outcome Refused(string argumentsJson, string message) =>
        new(argumentsJson, [], $"desktop_act {message} Nothing was done.");
}
