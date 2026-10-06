using System.Text.Json;

// An unsafe argument document is evidence, not a template-ready invocation.
// Only its replay representation changes; durable fields stay exact. Replayable
// objects are duplicate-free, depth <=32 and have persistable decoded text,
// matching the existing private-workflow correction contract.
// Counting, generation and maintenance must project the same call/result pair.
internal readonly record struct ToolCallReplay
{
    private readonly string? receivedArguments;

    private ToolCallReplay(HarnessToolCall received, bool replayable)
    {
        Call = replayable ? received : received with { ArgumentsJson = "{}" };
        receivedArguments = replayable ? null : received.ArgumentsJson;
    }

    internal HarnessToolCall Call { get; }
    internal bool ArgumentsReplaced => receivedArguments is not null;

    internal static ToolCallReplay Create(HarnessToolCall received) =>
        new(received, IsObject(received.ArgumentsJson));

    internal string ResultContent(string content) => !ArgumentsReplaced ? content
        : JsonSerializer.Serialize(new
        {
            harnessReplay = new
            {
                argumentsReplacedForReplay = true,
                receivedArguments
            },
            // An outer envelope preserves arbitrary result text, including JSON
            // which already has a harnessReplay key, without overwriting it.
            receivedResult = content
        });

    private static bool ValidJson(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
                if (!names.Add(property.Name) || !TextBounds.IsPersistable(property.Name)
                    || !ValidJson(property.Value)) return false;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) if (!ValidJson(item)) return false;
        }
        else if (value.ValueKind == JsonValueKind.String
            && !TextBounds.IsPersistable(value.GetString()!)) return false;
        return true;
    }

    private static bool IsObject(string arguments)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments, new JsonDocumentOptions { MaxDepth = 32 });
            return document.RootElement.ValueKind == JsonValueKind.Object && ValidJson(document.RootElement);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { return false; }
    }
}
