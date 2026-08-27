using System.Text.Json;

internal sealed record ProviderTurnMessage(
    string Role,
    string? Content,
    string? ProviderToolCallId = null,
    IReadOnlyList<ProviderTurnToolCall>? ToolCalls = null);

internal sealed record ProviderTurnToolDeclaration(
    string Name,
    string Description,
    JsonElement InputSchema);

internal sealed record ProviderTurnToolCall(
    string ProviderCallId,
    string Name,
    JsonElement Arguments);

internal sealed record ProviderTurnToolResult(string Content, bool Success);

internal sealed record ProviderTurnRequest(
    IReadOnlyList<ProviderTurnMessage> Messages,
    string SelectedModel,
    string? ProviderThreadId = null,
    IReadOnlyList<ProviderTurnToolDeclaration>? Tools = null,
    Func<ProviderTurnToolCall, CancellationToken, Task<ProviderTurnToolResult>>? ToolCallback = null,
    Func<string, ValueTask>? ContentDeltaCallback = null,
    Func<string, ValueTask>? ReasoningDeltaCallback = null,
    string? WorkingDirectory = null,
    int? MaxCompletionTokens = null,
    string ToolChoice = "auto",
    Action<int>? ResponseProgress = null,
    string? ReasoningEffort = null);

internal sealed record ProviderTurnUsage(
    long? PromptTokens,
    long? CompletionTokens,
    long? CachedPromptTokens);

internal sealed record ProviderTurnResult(
    string? ProviderThreadId,
    string? ProviderTurnId,
    string? AssistantContent,
    string? ReasoningContent,
    IReadOnlyList<ProviderTurnToolCall> ToolCalls,
    ProviderTurnUsage Usage,
    string FinishReason);

internal interface IProviderTurnExecutor
{
    string ProviderType { get; }

    Task<ProviderTurnResult> ExecuteTurnAsync(
        ProviderConfig provider,
        ProviderTurnRequest request,
        CancellationToken cancellationToken);
}

internal sealed class OpenAiHttpProviderTurnExecutor(IProviderAdapter adapter) : IProviderTurnExecutor
{
    public string ProviderType => adapter.ProviderType;

    public async Task<ProviderTurnResult> ExecuteTurnAsync(
        ProviderConfig provider,
        ProviderTurnRequest request,
        CancellationToken cancellationToken)
    {
        ValidateRequest(provider, request);
        if (request.ProviderThreadId is not null)
            throw new InvalidOperationException($"{ProviderType} does not support durable provider thread IDs.");
        if (request.ReasoningEffort is not null)
            throw new InvalidOperationException($"{ProviderType} does not advertise reasoning-effort selection.");
        if (request.MaxCompletionTokens is not > 0)
            throw new InvalidOperationException($"{ProviderType} requires caller-supplied positive completion-token admission.");

        var messages = request.Messages.Select(ToOpenAiMessage).Cast<object>().ToArray();
        var turn = await adapter.CompleteChatAsync(
            provider,
            messages,
            request.MaxCompletionTokens.Value,
            request.ToolChoice,
            request.ContentDeltaCallback ?? NoDelta,
            request.ReasoningDeltaCallback ?? NoDelta,
            cancellationToken,
            request.ResponseProgress ?? (_ => { }));
        var toolCalls = turn.ToolCalls.Select(call => new ProviderTurnToolCall(
            call.Id,
            call.Name,
            ParseArguments(call.ArgumentsJson))).ToArray();
        var usage = turn.Usage is null
            ? new ProviderTurnUsage(null, null, null)
            : new ProviderTurnUsage(
                turn.Usage.PromptTokens,
                turn.Usage.CompletionTokens,
                turn.Usage.CachedPromptTokens);
        return new(
            null,
            null,
            turn.Content,
            turn.ReasoningContent,
            toolCalls,
            usage,
            turn.FinishReason);
    }

    private static Dictionary<string, object?> ToOpenAiMessage(ProviderTurnMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Role))
            throw new ArgumentException("Provider message role is required.", nameof(message));
        var result = new Dictionary<string, object?>
        {
            ["role"] = message.Role,
            ["content"] = message.Content
        };
        if (message.ProviderToolCallId is not null)
            result["tool_call_id"] = message.ProviderToolCallId;
        if (message.ToolCalls is { Count: > 0 })
        {
            result["tool_calls"] = message.ToolCalls.Select(call => new
            {
                id = call.ProviderCallId,
                type = "function",
                function = new { name = call.Name, arguments = call.Arguments.GetRawText() }
            }).ToArray();
        }
        return result;
    }

    private static JsonElement ParseArguments(string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            return document.RootElement.Clone();
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("Provider returned invalid tool-call arguments JSON.", exception);
        }
    }

    private void ValidateRequest(ProviderConfig provider, ProviderTurnRequest request)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(provider.Type, ProviderType, StringComparison.Ordinal))
            throw new InvalidOperationException("Provider type did not match the selected executor.");
        if (string.IsNullOrWhiteSpace(request.SelectedModel))
            throw new ArgumentException("Selected model is required.", nameof(request));
        if (!string.Equals(request.SelectedModel, provider.Model, StringComparison.Ordinal))
            throw new InvalidOperationException("Selected model did not match the provider configuration.");
        if (request.Messages is not { Count: > 0 })
            throw new ArgumentException("At least one ordered provider message is required.", nameof(request));
    }

    private static ValueTask NoDelta(string _) => ValueTask.CompletedTask;
}

internal sealed class CodexProviderAdapter(
    ICodexAppServerRuntime runtime,
    CodexSettings settings) : IProviderTurnExecutor
{
    private static readonly CodexAppServerProtocol.ClientInfo ClientInfo =
        new("harness", "1", "Harness");
    private static readonly JsonSerializerOptions MessageJsonOptions = new(JsonSerializerDefaults.Web);

    public string ProviderType => ProviderTypes.Codex;

    public async Task<ProviderTurnResult> ExecuteTurnAsync(
        ProviderConfig provider,
        ProviderTurnRequest request,
        CancellationToken cancellationToken)
    {
        ValidateRequest(provider, request);
        var tools = request.Tools?.Select(tool => new CodexAppServerProtocol.DynamicToolSpec(
            "function", tool.Name, tool.Description, tool.InputSchema)).ToArray();
        var result = await runtime.ExecuteAsync(
            settings.LaunchOptions(request.WorkingDirectory),
            ClientInfo,
            new CodexAppServerExecution(
                SerializeMessages(request.Messages),
                request.ProviderThreadId,
                request.WorkingDirectory,
                request.SelectedModel,
                DynamicTools: tools,
                ReasoningEffort: request.ReasoningEffort),
            request.ToolCallback is null ? null : async (call, token) =>
            {
                var toolResult = await request.ToolCallback(
                    new ProviderTurnToolCall(call.CallId, call.Tool, call.Arguments.Clone()),
                    token);
                if (toolResult is null)
                    throw new InvalidOperationException("Provider tool callback returned no result.");
                return new CodexAppServerProtocol.DynamicToolCallResponse(
                    [CodexAppServerProtocol.DynamicToolCallOutputContentItem.FromText(toolResult.Content)],
                    toolResult.Success);
            },
            provider.RequestTimeout,
            request.ContentDeltaCallback,
            request.ReasoningDeltaCallback,
            cancellationToken);

        return new(
            result.ThreadId,
            result.TurnId,
            result.AssistantText,
            result.ReasoningText,
            [],
            new ProviderTurnUsage(null, null, null),
            result.Status);
    }

    internal static string SerializeMessages(IReadOnlyList<ProviderTurnMessage> messages) =>
        JsonSerializer.Serialize(new { messages }, MessageJsonOptions);

    private static void ValidateRequest(ProviderConfig provider, ProviderTurnRequest request)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(request);
        if (!string.Equals(provider.Type, ProviderTypes.Codex, StringComparison.Ordinal))
            throw new InvalidOperationException("Codex executor requires a Codex provider configuration.");
        if (string.IsNullOrWhiteSpace(request.SelectedModel))
            throw new ArgumentException("Selected model is required.", nameof(request));
        if (!string.Equals(request.SelectedModel, provider.Model, StringComparison.Ordinal))
            throw new InvalidOperationException("Selected model did not match the provider configuration.");
        if (request.Messages is not { Count: > 0 })
            throw new ArgumentException("At least one ordered provider message is required.", nameof(request));
        if (request.Tools is { Count: > 0 } && request.ToolCallback is null)
            throw new ArgumentException("A tool callback is required when Codex dynamic tools are declared.", nameof(request));
        foreach (var message in request.Messages)
        {
            if (string.IsNullOrWhiteSpace(message.Role))
                throw new ArgumentException("Provider message role is required.", nameof(request));
        }
    }
}
