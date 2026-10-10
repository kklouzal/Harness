using System.Text.Json.Nodes;

// A tool that accepted an unambiguous non-canonical argument reports the canonical
// form in its successful result (one short line), so the model learns it. Validators
// stay authoritative for everything else.
internal static class ToolResultNote
{
    internal static string? Join(params string?[] notes)
    {
        var present = notes.Where(note => !string.IsNullOrEmpty(note)).ToArray();
        return present.Length == 0 ? null : string.Join(" ", present);
    }

    internal static string Append(string json, string? note)
    {
        if (string.IsNullOrEmpty(note)) return json;
        var result = JsonNode.Parse(json) as JsonObject
            ?? throw new InvalidOperationException("A tool result note requires a JSON object result.");
        result["note"] = result["note"] is JsonValue existing && existing.TryGetValue<string>(out var text)
            && text.Length > 0 ? $"{note} {text}" : note;
        return result.ToJsonString();
    }
}
