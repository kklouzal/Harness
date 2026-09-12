using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

// Private workflow history only. These pairs report Core-owned action results;
// constructing them never authorizes or dispatches a foreground tool.
internal static class PrivateToolFeedback
{
    internal const int MaximumCalls = 64;

    internal static bool HasValidIdentity(HarnessToolCall call) =>
        !string.IsNullOrWhiteSpace(call.CallId) && call.CallId.Length <= HarnessProviderLimits.MaxToolCallIdLength
        && TextBounds.IsPersistable(call.CallId) && !string.IsNullOrEmpty(call.Name) && call.Name.Length <= 64
        && call.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    internal static IReadOnlyList<HarnessMessage> Append(IReadOnlyList<HarnessMessage> messages,
        IReadOnlyList<HarnessToolCall> receivedCalls, string resultContent)
    {
        if (receivedCalls.Count == 0) return messages;
        if (receivedCalls.Count > MaximumCalls) throw new ArgumentException("Private feedback exceeds its call bound.");
        var existing = messages.SelectMany(message => message.ToolCalls).Select(call => call.CallId)
            .ToHashSet(StringComparer.Ordinal);
        var ordinal = messages.Count;
        string prefix;
        do { prefix = "private_feedback_" + (ordinal++).ToString(CultureInfo.InvariantCulture); }
        while (Enumerable.Range(0, receivedCalls.Count).Any(index => existing.Contains(prefix + "_" + index.ToString(CultureInfo.InvariantCulture))));
        return messages.Concat(Create(receivedCalls, resultContent, prefix)).ToArray();
    }

    // The caller owns a unique observation-local prefix (for example attempt ID
    // plus continuation ordinal). All original identities remain in the results.
    internal static IReadOnlyList<HarnessMessage> Create(IReadOnlyList<HarnessToolCall> receivedCalls,
        string resultContent, string callIdPrefix)
    {
        if (receivedCalls.Count == 0) return [];
        if (receivedCalls.Count > MaximumCalls || string.IsNullOrEmpty(callIdPrefix) || callIdPrefix.Length > 180
            || callIdPrefix.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')))
            throw new ArgumentException("Private feedback requires a bounded call group and valid unique prefix.");
        var characters = (long)resultContent.Length * receivedCalls.Count;
        foreach (var call in receivedCalls)
        {
            if (!HasValidIdentity(call) || call.ArgumentsJson is null || !TextBounds.IsPersistable(call.ArgumentsJson))
                throw new ArgumentException("Private feedback requires complete persistable received calls.");
            characters += call.ArgumentsJson.Length + call.CallId.Length + call.Name.Length;
        }
        if (characters > HarnessProviderLimits.MaxProviderResponseBytes || !TextBounds.IsPersistable(resultContent))
            throw new ArgumentException("Private feedback exceeds its input bound or contains invalid text.");
        var calls = new HarnessToolCall[receivedCalls.Count];
        var results = new HarnessMessage[receivedCalls.Count + 1];
        for (var index = 0; index < receivedCalls.Count; index++)
        {
            var received = receivedCalls[index];
            var id = callIdPrefix + "_" + index.ToString(CultureInfo.InvariantCulture);
            var replayable = IsObject(received.ArgumentsJson);
            calls[index] = new(id, received.Name, replayable ? received.ArgumentsJson : "{}");
            JsonObject payload;
            try { payload = JsonNode.Parse(resultContent, documentOptions: new() { MaxDepth = 32 }) as JsonObject ?? new() { ["result"] = resultContent }; }
            catch (JsonException) { payload = new() { ["result"] = resultContent }; }
            // Never overwrite a workflow field with transport metadata.
            if (payload.ContainsKey("harnessReplay")) throw new ArgumentException("Private result reserves harnessReplay for transport provenance.");
            payload["harnessReplay"] = new JsonObject
            {
                ["receivedCallId"] = received.CallId,
                ["argumentsReplacedForReplay"] = !replayable
            };
            if (!replayable) payload["harnessReplay"]!["receivedArguments"] = received.ArgumentsJson;
            results[index + 1] = HarnessMessage.ToolResult(id, payload.ToJsonString());
        }
        results[0] = HarnessMessage.Assistant(null, calls);
        if (HarnessTranscript.MeasureUtf8(results) > HarnessProviderLimits.MaxProviderResponseBytes)
            throw new ArgumentException("Private feedback exceeds its serialized byte bound.");
        return results;
    }

    private static bool ValidJson(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
                if (!names.Add(property.Name) || !TextBounds.IsPersistable(property.Name) || !ValidJson(property.Value)) return false;
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) if (!ValidJson(item)) return false;
        }
        else if (value.ValueKind == JsonValueKind.String && !TextBounds.IsPersistable(value.GetString()!)) return false;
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
