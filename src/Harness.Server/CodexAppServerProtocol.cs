using System.Text.Json;
using System.Text.Json.Serialization;

internal static class CodexAppServerProtocol
{
    internal const string InitializeMethod = "initialize";
    internal const string InitializedMethod = "initialized";
    internal const string ThreadStartMethod = "thread/start";
    internal const string ThreadResumeMethod = "thread/resume";
    internal const string TurnStartMethod = "turn/start";
    internal const string TurnInterruptMethod = "turn/interrupt";
    internal const string TurnCompletedMethod = "turn/completed";
    internal const string AgentMessageDeltaMethod = "item/agentMessage/delta";
    internal const string ReasoningTextDeltaMethod = "item/reasoning/textDelta";
    internal const string ReasoningSummaryTextDeltaMethod = "item/reasoning/summaryTextDelta";
    internal const string ItemCompletedMethod = "item/completed";
    internal const string DynamicToolCallMethod = "item/tool/call";

    internal sealed record ClientInfo(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("version")] string Version,
        [property: JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null);

    internal sealed record InitializeParams(
        [property: JsonPropertyName("clientInfo")] ClientInfo ClientInfo,
        [property: JsonPropertyName("capabilities"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        InitializeCapabilities? Capabilities = null);

    internal sealed record InitializeCapabilities(
        [property: JsonPropertyName("experimentalApi"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        bool ExperimentalApi = false);

    internal sealed record InitializeResponse(
        [property: JsonPropertyName("userAgent")] string UserAgent,
        [property: JsonPropertyName("platformFamily")] string PlatformFamily,
        [property: JsonPropertyName("platformOs")] string PlatformOs,
        [property: JsonPropertyName("codexHome")] string CodexHome);

    internal sealed record DynamicToolSpec(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("inputSchema")] JsonElement InputSchema,
        [property: JsonPropertyName("deferLoading"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DeferLoading = false);

    internal sealed record ThreadStartParams(
        [property: JsonPropertyName("cwd"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cwd = null,
        [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
        [property: JsonPropertyName("modelProvider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelProvider = null,
        [property: JsonPropertyName("dynamicTools"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<DynamicToolSpec>? DynamicTools = null,
        [property: JsonPropertyName("ephemeral"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Ephemeral = null);

    internal sealed record ThreadResumeParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("cwd"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cwd = null,
        [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
        [property: JsonPropertyName("modelProvider"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ModelProvider = null);

    internal sealed record ThreadStartResponse([property: JsonPropertyName("thread")] Thread Thread);
    internal sealed record ThreadResumeResponse([property: JsonPropertyName("thread")] Thread Thread);
    internal sealed record Thread([property: JsonPropertyName("id")] string Id);

    internal sealed record TextUserInput(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string Text)
    {
        internal static TextUserInput FromText(string text) => new("text", text);
    }

    internal sealed record TurnStartParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("input")] IReadOnlyList<TextUserInput> Input,
        [property: JsonPropertyName("cwd"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cwd = null,
        [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null);

    internal sealed record TurnStartResponse([property: JsonPropertyName("turn")] Turn Turn);
    internal sealed record TurnInterruptParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId);
    internal sealed record TurnInterruptResponse;

    internal sealed record Turn(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("items")] IReadOnlyList<JsonElement>? Items = null,
        [property: JsonPropertyName("error")] TurnError? Error = null);
    internal sealed record TurnError([property: JsonPropertyName("message")] string Message);
    internal sealed record TurnCompletedNotification(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turn")] Turn Turn);

    internal sealed record ScopedDeltaNotification(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId,
        [property: JsonPropertyName("itemId")] string ItemId,
        [property: JsonPropertyName("delta")] string Delta);

    internal sealed record ItemCompletedNotification(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId,
        [property: JsonPropertyName("item")] JsonElement Item);

    internal sealed record DynamicToolCallParams(
        [property: JsonPropertyName("threadId")] string ThreadId,
        [property: JsonPropertyName("turnId")] string TurnId,
        [property: JsonPropertyName("callId")] string CallId,
        [property: JsonPropertyName("namespace")] string? Namespace,
        [property: JsonPropertyName("tool")] string Tool,
        [property: JsonPropertyName("arguments")] JsonElement Arguments);

    internal sealed record DynamicToolCallResponse(
        [property: JsonPropertyName("contentItems")] IReadOnlyList<DynamicToolCallOutputContentItem> ContentItems,
        [property: JsonPropertyName("success")] bool Success);
    internal sealed record DynamicToolCallOutputContentItem(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("text")] string Text)
    {
        internal static DynamicToolCallOutputContentItem FromText(string text) => new("inputText", text);
    }
}
