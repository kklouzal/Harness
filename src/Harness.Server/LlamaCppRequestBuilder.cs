using System.Text.Json;

internal static class LlamaCppRequestBuilder
{
    internal static List<object> CreateInitialMessages(
        string systemPrompt,
        IEnumerable<(string Role, string Content)> durableMessages,
        string? candidateUserMessage = null)
    {
        var aggregateContentBytes = 0;
        AddContextContentBytes(ref aggregateContentBytes, systemPrompt);
        var messages = new List<object>
        {
            Message("system", systemPrompt)
        };

        foreach (var (role, content) in durableMessages)
        {
            AddContextContentBytes(ref aggregateContentBytes, content);
            messages.Add(Message(role, content));
        }

        if (candidateUserMessage is not null)
        {
            AddContextContentBytes(ref aggregateContentBytes, candidateUserMessage);
            messages.Add(Message("user", candidateUserMessage));
        }

        return messages;
    }

    internal static byte[] SerializeChatRequest(
        string model,
        IReadOnlyList<object> messages,
        bool stream,
        int maxCompletionTokens) => SerializeAndBound(new
        {
            model,
            stream,
            max_tokens = maxCompletionTokens,
            stream_options = stream ? new { include_usage = true } : null,
            messages,
            tools = ToolDefinitions,
            tool_choice = "auto"
        });

    internal static byte[] SerializeApplyTemplateRequest(IReadOnlyList<object> messages) =>
        SerializeAndBound(new
        {
            messages,
            tools = ToolDefinitions,
            tool_choice = "auto"
        });

    private static readonly object[] ToolDefinitions =
    [
        ExecTool.Definition,
        MemoryTools.SearchDefinition,
        MemoryTools.GetDefinition,
        MemoryWikiTools.SearchDefinition,
        MemoryWikiTools.GetDefinition,
        MemoryWikiTools.UpsertDefinition
    ];

    internal static void AddContextContentBytes(ref int aggregateBytes, string content)
    {
        var contentBytes = System.Text.Encoding.UTF8.GetByteCount(content);
        if (contentBytes > RunWorker.MaxAggregateContextContentBytes - aggregateBytes)
        {
            throw new InvalidOperationException(
                "Provider context exceeded the 1 MiB aggregate UTF-8 content limit.");
        }

        aggregateBytes += contentBytes;
    }

    private static Dictionary<string, object?> Message(string role, string content) => new()
    {
        ["role"] = role,
        ["content"] = content
    };

    private static byte[] SerializeAndBound(object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        if (bytes.Length > RunWorker.MaxProviderRequestBytes)
        {
            throw new InvalidOperationException("llama.cpp request exceeded the 4 MiB limit.");
        }

        return bytes;
    }
}
