using System.Text.Json;

internal static class LlamaCppRequestBuilder
{
    internal sealed record DurableMessage(
        Guid Id,
        Guid? RunId,
        int? RunSequence,
        string Role,
        string Content,
        DateTime CreatedAt);

    internal sealed record DurableToolExecution(
        Guid Id,
        Guid RunId,
        int RunSequence,
        string ProviderCallId,
        string ToolName,
        string ArgumentsJson,
        string ResultContent,
        bool IsSummary,
        Guid ProviderTurnId,
        Guid? AssistantMessageId,
        DateTime CreatedAt);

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

    internal static List<object> CreateInitialMessages(
        string systemPrompt,
        IReadOnlyList<DurableMessage> durableMessages,
        IReadOnlyList<DurableToolExecution> durableTools)
    {
        ArgumentNullException.ThrowIfNull(durableMessages);
        ArgumentNullException.ThrowIfNull(durableTools);

        var aggregateContentBytes = 0;
        AddContextContentBytes(ref aggregateContentBytes, systemPrompt);
        var result = new List<object> { Message("system", systemPrompt) };
        var linkedAssistantIds = durableTools
            .Where(tool => tool.AssistantMessageId.HasValue)
            .Select(tool => tool.AssistantMessageId!.Value)
            .ToHashSet();

        var ordinary = durableMessages.Where(message => message.RunId is null)
            .Select(message => new DurableEnvelope(
                message.CreatedAt, 0, message.Id,
                [new DurableEntry(message.RunSequence ?? 0, 0, message.Id, message, null)]));
        var runMessages = durableMessages.Where(message => message.RunId.HasValue)
            .GroupBy(message => message.RunId!.Value)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var runTools = durableTools.GroupBy(tool => tool.RunId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var envelopes = ordinary.ToList();

        foreach (var runId in runMessages.Keys.Concat(runTools.Keys).Distinct().Order())
        {
            var messages = runMessages.GetValueOrDefault(runId) ?? [];
            var tools = runTools.GetValueOrDefault(runId) ?? [];
            if (messages.Length == 0 || messages.Count(message => message.RunSequence == 0) != 1)
            {
                throw new InvalidOperationException(
                    $"Durable run '{runId}' must contain exactly one run-sequence-zero message.");
            }
            var createdAt = messages.FirstOrDefault(message => message.RunSequence == 0)?.CreatedAt
                ?? throw new InvalidOperationException(
                    $"Durable run '{runId}' has no run-sequence-zero message.");
            foreach (var group in tools.GroupBy(tool => tool.ProviderTurnId))
            {
                var assistantIds = group.Select(tool => tool.AssistantMessageId).Distinct().ToArray();
                if (assistantIds.Length != 1)
                {
                    throw new InvalidOperationException(
                        $"Durable provider turn '{group.Key}' has inconsistent assistant linkage.");
                }
                if (assistantIds[0] is Guid assistantId
                    && durableMessages.Count(message => message.Id == assistantId) != 1)
                {
                    throw new InvalidOperationException(
                        $"Durable provider turn '{group.Key}' references a missing assistant message.");
                }
            }
            var entries = messages
                .Where(message => !linkedAssistantIds.Contains(message.Id))
                .Select(message => new DurableEntry(
                    message.RunSequence ?? throw new InvalidOperationException(
                        $"Durable run message '{message.Id}' has no run sequence."),
                    0, message.Id, message, null))
                .Concat(tools.GroupBy(tool => tool.ProviderTurnId)
                    .Select(group =>
                    {
                        var ordered = group.OrderBy(tool => tool.RunSequence).ThenBy(tool => tool.Id).ToArray();
                        return new DurableEntry(
                            ordered[0].RunSequence, 1, ordered[0].Id, null, ordered);
                    }))
                .OrderBy(entry => entry.RunSequence)
                .ThenBy(entry => entry.TieBreak)
                .ThenBy(entry => entry.Id)
                .ToArray();
            envelopes.Add(new DurableEnvelope(createdAt, 1, runId, entries));
        }

        foreach (var entry in envelopes.OrderBy(envelope => envelope.CreatedAt)
                     .ThenBy(envelope => envelope.TieBreak)
                     .ThenBy(envelope => envelope.Id)
                     .SelectMany(envelope => envelope.Entries))
        {
            if (entry.Message is { } message)
            {
                AddContextContentBytes(ref aggregateContentBytes, message.Content);
                result.Add(Message(message.Role, message.Content));
                continue;
            }

            var tools = entry.Tools!;
            var assistantId = tools[0].AssistantMessageId;
            var assistantContent = assistantId.HasValue
                ? durableMessages.Single(message => message.Id == assistantId.Value).Content
                : null;
            if (assistantContent is not null)
                AddContextContentBytes(ref aggregateContentBytes, assistantContent);
            result.Add(new Dictionary<string, object?>
            {
                ["role"] = "assistant",
                ["content"] = assistantContent,
                ["tool_calls"] = tools.Select(tool => new
                {
                    id = tool.ProviderCallId,
                    type = "function",
                    function = new { name = tool.ToolName, arguments = tool.ArgumentsJson }
                }).ToArray()
            });
            foreach (var tool in tools)
            {
                var resultContent = tool.IsSummary
                    ? SummaryResultContent(tool.ResultContent)
                    : tool.ResultContent;
                AddContextContentBytes(ref aggregateContentBytes, resultContent);
                result.Add(new Dictionary<string, object?>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = tool.ProviderCallId,
                    ["content"] = resultContent
                });
            }
        }

        return result;
    }

    private sealed record DurableEnvelope(
        DateTime CreatedAt,
        int TieBreak,
        Guid Id,
        IReadOnlyList<DurableEntry> Entries);

    private sealed record DurableEntry(
        int RunSequence,
        int TieBreak,
        Guid Id,
        DurableMessage? Message,
        IReadOnlyList<DurableToolExecution>? Tools);

    internal static byte[] SerializeChatRequest(
        string model,
        IReadOnlyList<object> messages,
        bool stream,
        int maxCompletionTokens,
        string toolChoice = "auto") => SerializeAndBound(new
        {
            model,
            stream,
            max_tokens = maxCompletionTokens,
            stream_options = stream ? new { include_usage = true } : null,
            messages,
            tools = ToolDefinitions,
            tool_choice = ValidateToolChoice(toolChoice)
        });

    internal static byte[] SerializeApplyTemplateRequest(
        IReadOnlyList<object> messages,
        string toolChoice = "auto") =>
        SerializeAndBound(new
        {
            messages,
            tools = ToolDefinitions,
            tool_choice = ValidateToolChoice(toolChoice)
        });

    internal static byte[] SerializeVllmTokenizeRequest(
        string model,
        IReadOnlyList<object> messages,
        string toolChoice) =>
        SerializeAndBound(new
        {
            model,
            messages,
            tools = ToolDefinitions,
            tool_choice = ValidateToolChoice(toolChoice),
            add_generation_prompt = true,
            add_special_tokens = false
        });

    internal static byte[] SerializePlainChatRequest(
        string model,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        double? temperature = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["model"] = model,
            ["stream"] = false,
            ["max_tokens"] = maxCompletionTokens,
            ["messages"] = messages
        };
        if (temperature is not null) payload["temperature"] = temperature.Value;
        return SerializeAndBound(payload);
    }

    private static string ValidateToolChoice(string toolChoice) => toolChoice switch
    {
        "auto" or "required" => toolChoice,
        _ => throw new ArgumentOutOfRangeException(nameof(toolChoice), toolChoice,
            "Tool choice must be 'auto' or 'required'.")
    };

    private static readonly object[] ToolDefinitions =
    [
        ExecTool.Definition,
        ExecStatusTool.Definition,
        ExecCancelTool.Definition,
        FileTools.ReadDefinition,
        FileTools.EditDefinition,
        FileTools.CreateDefinition,
        MemoryTools.SearchDefinition,
        MemoryTools.GetDefinition,
        MemoryTools.WriteDefinition
    ];

    internal static IReadOnlyList<ProviderTurnToolDeclaration> ProviderTurnTools =>
        ToolDefinitions.Select(definition =>
        {
            var function = JsonSerializer.SerializeToElement(definition).GetProperty("function");
            return new ProviderTurnToolDeclaration(
                function.GetProperty("name").GetString()
                    ?? throw new InvalidOperationException("Tool declaration omitted its name."),
                function.GetProperty("description").GetString()
                    ?? throw new InvalidOperationException("Tool declaration omitted its description."),
                function.GetProperty("parameters").Clone());
        }).ToArray();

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

    internal static string SummaryResultContent(string summary) =>
        "Durable summary of the earlier tool call/result pair: " + summary;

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
