using System.Text;
using System.Text.Json;
using System.Threading.Channels;

internal sealed record CodexAppServerExecution(
    string Prompt,
    string? ThreadId = null,
    string? Cwd = null,
    string? Model = null,
    string? ModelProvider = null,
    IReadOnlyList<CodexAppServerProtocol.DynamicToolSpec>? DynamicTools = null,
    string? ReasoningEffort = null);

internal sealed record CodexAppServerEvent(
    string Kind,
    string ThreadId,
    string TurnId,
    string? ItemId = null,
    string? CallId = null,
    string? Text = null);

internal sealed record CodexAppServerResult(
    string ThreadId,
    string TurnId,
    string Status,
    string AssistantText,
    string ReasoningText,
    IReadOnlyList<CodexAppServerEvent> Events);

internal interface ICodexAppServerRuntime
{
    Task<CodexAppServerResult> ExecuteAsync(
        CodexAppServerLaunchOptions launchOptions,
        CodexAppServerProtocol.ClientInfo clientInfo,
        CodexAppServerExecution execution,
        Func<CodexAppServerProtocol.DynamicToolCallParams, CancellationToken,
            Task<CodexAppServerProtocol.DynamicToolCallResponse>>? dynamicToolHandler = null,
        TimeSpan? timeout = null,
        Func<string, ValueTask>? onContentDelta = null,
        Func<string, ValueTask>? onReasoningDelta = null,
        CancellationToken cancellationToken = default);
}

internal sealed class CodexAppServerRuntime(CodexAppServerClient client) : ICodexAppServerRuntime
{
    internal static readonly TimeSpan DefaultExecutionTimeout = TimeSpan.FromMinutes(5);
    internal const int MaxRetainedEventCount = 10_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { MaxDepth = 64 };
    private int _active;

    public async Task<CodexAppServerResult> ExecuteAsync(
        CodexAppServerLaunchOptions launchOptions,
        CodexAppServerProtocol.ClientInfo clientInfo,
        CodexAppServerExecution execution,
        Func<CodexAppServerProtocol.DynamicToolCallParams, CancellationToken,
            Task<CodexAppServerProtocol.DynamicToolCallResponse>>? dynamicToolHandler = null,
        TimeSpan? timeout = null,
        Func<string, ValueTask>? onContentDelta = null,
        Func<string, ValueTask>? onReasoningDelta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(execution);
        if (string.IsNullOrWhiteSpace(execution.Prompt))
            throw new ArgumentException("Codex app-server prompt is required.", nameof(execution));
        var executionTimeout = timeout ?? DefaultExecutionTimeout;
        if (executionTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(timeout));
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw new InvalidOperationException("Codex app-server runtime does not support overlapping executions.");

        using var timeoutSource = new CancellationTokenSource(executionTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
        var deadline = DateTime.UtcNow + executionTimeout;
        CodexAppServerConnection? connection = null;
        string? threadId = null;
        string? turnId = null;
        try
        {
            connection = await client.ConnectAsync(
                launchOptions, clientInfo, executionTimeout, linked.Token,
                execution.DynamicTools is { Count: > 0 }
                    ? new CodexAppServerProtocol.InitializeCapabilities(ExperimentalApi: true)
                    : null);

            threadId = execution.ThreadId is null
                ? RequireId((await connection.RequestAsync<CodexAppServerProtocol.ThreadStartResponse>(
                    CodexAppServerProtocol.ThreadStartMethod,
                    new CodexAppServerProtocol.ThreadStartParams(
                        execution.Cwd, execution.Model, execution.ModelProvider,
                        execution.DynamicTools, Ephemeral: false), executionTimeout, linked.Token)).Thread?.Id, "thread")
                : RequireMatchingId((await connection.RequestAsync<CodexAppServerProtocol.ThreadResumeResponse>(
                    CodexAppServerProtocol.ThreadResumeMethod,
                    new CodexAppServerProtocol.ThreadResumeParams(
                        RequireId(execution.ThreadId, "thread"), execution.Cwd,
                        execution.Model, execution.ModelProvider), executionTimeout, linked.Token)).Thread?.Id,
                    execution.ThreadId, "resumed thread");

            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero) linked.Token.ThrowIfCancellationRequested();
            using var notifications = connection.CollectProtocolNotifications();
            var turnResponse = await connection.RequestAsync<CodexAppServerProtocol.TurnStartResponse>(
                CodexAppServerProtocol.TurnStartMethod,
                new CodexAppServerProtocol.TurnStartParams(
                    threadId, [CodexAppServerProtocol.TextUserInput.FromText(execution.Prompt)],
                    execution.Cwd, execution.Model, execution.ReasoningEffort), remaining, linked.Token);
            var startedTurn = turnResponse.Turn
                ?? throw new CodexAppServerProtocolException("Codex app-server turn/start omitted a turn.");
            turnId = RequireId(startedTurn.Id, "turn");
            if (!string.Equals(startedTurn.Status, "inProgress", StringComparison.Ordinal))
                throw new CodexAppServerProtocolException("Codex app-server turn/start returned a non-running turn.");

            return await CollectAsync(
                connection, notifications, threadId, turnId, dynamicToolHandler,
                onContentDelta, onReasoningDelta, linked.Token);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            await TryInterruptAsync(connection, threadId, turnId);
            throw new TimeoutException("Codex app-server execution exceeded its configured timeout.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TryInterruptAsync(connection, threadId, turnId);
            throw;
        }
        finally
        {
            if (connection is not null) await connection.DisposeAsync();
            Volatile.Write(ref _active, 0);
        }
    }

    private static async Task<CodexAppServerResult> CollectAsync(
        CodexAppServerConnection connection,
        CodexAppServerNotificationCollector notifications,
        string threadId,
        string turnId,
        Func<CodexAppServerProtocol.DynamicToolCallParams, CancellationToken,
            Task<CodexAppServerProtocol.DynamicToolCallResponse>>? dynamicToolHandler,
        Func<string, ValueTask>? onContentDelta,
        Func<string, ValueTask>? onReasoningDelta,
        CancellationToken cancellationToken)
    {
        var assistant = new StringBuilder();
        var reasoning = new StringBuilder();
        var events = new List<CodexAppServerEvent>();
        var assistantBytes = 0;
        var reasoningBytes = 0;
        string? activeAssistantItemId = null;
        var activeAssistantStartLength = 0;
        var activeAssistantStartBytes = 0;
        var terminal = false;
        long terminalSequence = 0;

        using var pendingWaits = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<SequencedNotification> notificationWait =
            notifications.ReadAsync(pendingWaits.Token).AsTask();
        Task<SequencedServerRequest> requestWait = connection.ReadSequencedServerRequestAsync(pendingWaits.Token).AsTask();
        try
        {
            while (true)
            {
                await Task.WhenAny(notificationWait, requestWait);

                // Notifications are processed first so a queued terminal cannot be bypassed by
                // a simultaneously actionable request. A request observed with that terminal is
                // rejected below rather than being executed against a completed turn.
                if (notificationWait.IsCompleted)
                {
                    var sequencedNotification = await notificationWait;
                    notificationWait = notifications.ReadAsync(pendingWaits.Token).AsTask();
                    do
                    {
                        var notification = sequencedNotification.Value;
                        if (terminal)
                            throw new CodexAppServerProtocolException("Codex app-server sent a duplicate or out-of-order terminal notification.");
                        switch (notification.Method)
                        {
                            case CodexAppServerProtocol.AgentMessageDeltaMethod:
                            case CodexAppServerProtocol.ReasoningTextDeltaMethod:
                            case CodexAppServerProtocol.ReasoningSummaryTextDeltaMethod:
                                {
                                    var delta = Deserialize<CodexAppServerProtocol.ScopedDeltaNotification>(notification.Params, notification.Method);
                                    ValidateScope(delta.ThreadId, delta.TurnId, threadId, turnId);
                                    var itemId = RequireId(delta.ItemId, "item");
                                    if (notification.Method == CodexAppServerProtocol.AgentMessageDeltaMethod)
                                    {
                                        if (activeAssistantItemId is null)
                                        {
                                            activeAssistantItemId = itemId;
                                            activeAssistantStartLength = assistant.Length;
                                            activeAssistantStartBytes = assistantBytes;
                                        }
                                        activeAssistantItemId = RequireMatchingItemId(
                                            activeAssistantItemId, itemId, "assistant");
                                        assistantBytes = AppendBoundedContent(
                                            assistant, delta.Delta, assistantBytes,
                                            RunWorker.MaxAssistantContentBytes, "assistant");
                                        if (onContentDelta is not null)
                                            await onContentDelta(delta.Delta);
                                    }
                                    else
                                    {
                                        reasoningBytes = AppendBoundedContent(
                                            reasoning, delta.Delta, reasoningBytes,
                                            RunWorker.MaxReasoningContentBytes, "reasoning");
                                        if (onReasoningDelta is not null)
                                            await onReasoningDelta(delta.Delta);
                                    }
                                    RetainEvent(events, new(notification.Method, threadId, turnId, itemId, Text: delta.Delta));
                                    break;
                                }
                            case CodexAppServerProtocol.ItemCompletedMethod:
                                {
                                    var item = Deserialize<CodexAppServerProtocol.ItemCompletedNotification>(notification.Params, notification.Method);
                                    ValidateScope(item.ThreadId, item.TurnId, threadId, turnId);
                                    if (!item.Item.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
                                        throw new CodexAppServerProtocolException("Codex app-server item/completed omitted a valid item ID.");
                                    var itemId = RequireId(idElement.GetString(), "item");
                                    if (item.Item.TryGetProperty("type", out var type) && type.GetString() == "agentMessage")
                                    {
                                        if (!item.Item.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
                                            throw new CodexAppServerProtocolException("Codex app-server completed agent message omitted valid text.");
                                        var completedText = text.GetString();
                                        if (activeAssistantItemId is null)
                                        {
                                            assistantBytes = AppendBoundedContent(
                                                assistant, completedText, assistantBytes,
                                                RunWorker.MaxAssistantContentBytes, "assistant");
                                        }
                                        else
                                        {
                                            RequireMatchingItemId(activeAssistantItemId, itemId, "completed assistant");
                                            assistantBytes = ReplaceBoundedSuffix(
                                                assistant, activeAssistantStartLength, activeAssistantStartBytes,
                                                completedText,
                                                RunWorker.MaxAssistantContentBytes, "assistant");
                                            activeAssistantItemId = null;
                                        }
                                    }
                                    RetainEvent(events, new(notification.Method, threadId, turnId, itemId));
                                    break;
                                }
                            case CodexAppServerProtocol.TurnCompletedMethod:
                                {
                                    var completedTurn = Deserialize<CodexAppServerProtocol.TurnCompletedNotification>(notification.Params, notification.Method);
                                    ValidateScope(completedTurn.ThreadId, completedTurn.Turn.Id, threadId, turnId);
                                    terminal = true;
                                    terminalSequence = sequencedNotification.Sequence;
                                    var status = completedTurn.Turn.Status;
                                    if (status is not ("completed" or "failed" or "interrupted"))
                                        throw new CodexAppServerProtocolException("Codex app-server turn/completed returned a non-terminal status.");
                                    if (status == "failed")
                                        throw new CodexAppServerProtocolException(completedTurn.Turn.Error?.Message ?? "Codex app-server turn failed.");
                                    if (status == "interrupted")
                                        throw new OperationCanceledException("Codex app-server turn was interrupted.");
                                    RetainEvent(events, new(notification.Method, threadId, turnId));
                                    break;
                                }
                        }
                    } while (notifications.TryRead(out sequencedNotification));

                    if (terminal && requestWait.IsCompleted)
                    {
                        var outOfOrderRequest = await requestWait;
                        var errorMessage = outOfOrderRequest.Sequence >= terminalSequence
                            ? "Actionable request arrived at or after turn completion."
                            : "Actionable request was queued before turn completion but could not be safely executed.";
                        await TryRespondErrorAsync(connection, outOfOrderRequest.Value, -32600, errorMessage);
                        throw new CodexAppServerProtocolException(
                            errorMessage);
                    }
                }

                if (terminal)
                {
                    // A read already in progress provides a deterministic observation boundary:
                    // accept success only if no duplicate terminal or actionable request was already
                    // parsed by the connection when the first terminal was drained.
                    if (connection.HasParsedInboundAfter(terminalSequence))
                    {
                        await Task.WhenAny(notificationWait, requestWait);
                        continue;
                    }
                    return new(threadId, turnId, "completed", assistant.ToString(), reasoning.ToString(), events);
                }
                if (requestWait.IsCompleted)
                {
                    var request = (await requestWait).Value;
                    requestWait = connection.ReadSequencedServerRequestAsync(pendingWaits.Token).AsTask();
                    if (!string.Equals(request.Method, CodexAppServerProtocol.DynamicToolCallMethod, StringComparison.Ordinal))
                    {
                        await connection.RespondErrorAsync(request, -32601, "Unsupported Codex app-server request.", cancellationToken: cancellationToken);
                        throw new CodexAppServerProtocolException("Codex app-server sent an unknown actionable request.");
                    }
                    CodexAppServerProtocol.DynamicToolCallParams toolCall;
                    try
                    {
                        toolCall = Deserialize<CodexAppServerProtocol.DynamicToolCallParams>(request.Params, request.Method);
                        ValidateScope(toolCall.ThreadId, toolCall.TurnId, threadId, turnId);
                        RequireId(toolCall.CallId, "tool call");
                        RequireId(toolCall.Tool, "tool");
                    }
                    catch (CodexAppServerProtocolException)
                    {
                        await TryRespondErrorAsync(connection, request, -32602, "Invalid dynamic-tool call parameters.");
                        throw;
                    }
                    if (dynamicToolHandler is null)
                    {
                        await connection.RespondErrorAsync(request, -32601, "Dynamic tools are not configured.", cancellationToken: cancellationToken);
                        throw new CodexAppServerProtocolException("Codex app-server requested an unconfigured dynamic tool.");
                    }
                    var handlerTask = dynamicToolHandler(toolCall, cancellationToken)
                        ?? throw new CodexAppServerProtocolException("Dynamic-tool callback returned no response.");
                    var response = await handlerTask.WaitAsync(cancellationToken)
                        ?? throw new CodexAppServerProtocolException("Dynamic-tool callback returned no response.");
                    await connection.RespondAsync(request, response, cancellationToken: cancellationToken);
                    RetainEvent(events, new("toolCall", threadId, turnId, CallId: toolCall.CallId));
                }
            }
        }
        finally
        {
            pendingWaits.Cancel();
            await IgnoreCancellationAsync(notificationWait);
            await IgnoreCancellationAsync(requestWait);
        }

        throw new InvalidOperationException("Codex app-server collection ended without a terminal result.");
    }

    internal static int AppendBoundedContent(
        StringBuilder content, string? delta, int accumulatedBytes, int maxBytes, string label)
    {
        if (delta is null)
            throw new CodexAppServerProtocolException($"Codex app-server {label} delta was null.");
        var deltaBytes = Encoding.UTF8.GetByteCount(delta);
        if (deltaBytes > maxBytes - accumulatedBytes)
            throw new CodexAppServerProtocolException(
                $"Codex app-server {label} content exceeded the {maxBytes}-byte UTF-8 limit.");
        content.Append(delta);
        return accumulatedBytes + deltaBytes;
    }

    internal static int ReplaceBoundedContent(
        StringBuilder content, string? replacement, int maxBytes, string label)
    {
        if (replacement is null)
            throw new CodexAppServerProtocolException($"Codex app-server {label} replacement was null.");
        var replacementBytes = Encoding.UTF8.GetByteCount(replacement);
        if (replacementBytes > maxBytes)
            throw new CodexAppServerProtocolException(
                $"Codex app-server {label} content exceeded the {maxBytes}-byte UTF-8 limit.");
        content.Clear();
        content.Append(replacement);
        return replacementBytes;
    }

    internal static int ReplaceBoundedSuffix(
        StringBuilder content, int suffixStartLength, int prefixBytes,
        string? replacement, int maxBytes, string label)
    {
        if (replacement is null)
            throw new CodexAppServerProtocolException($"Codex app-server {label} replacement was null.");
        var replacementBytes = Encoding.UTF8.GetByteCount(replacement);
        if (replacementBytes > maxBytes - prefixBytes)
            throw new CodexAppServerProtocolException(
                $"Codex app-server {label} content exceeded the {maxBytes}-byte UTF-8 limit.");
        content.Length = suffixStartLength;
        content.Append(replacement);
        return prefixBytes + replacementBytes;
    }

    internal static void RetainEvent(
        List<CodexAppServerEvent> events,
        CodexAppServerEvent value,
        int maxEventCount = MaxRetainedEventCount)
    {
        if (events.Count >= maxEventCount)
            throw new CodexAppServerProtocolException(
                $"Codex app-server retained event count exceeded the {maxEventCount}-event limit.");
        events.Add(value);
    }

    private static async Task TryRespondErrorAsync(
        CodexAppServerConnection connection,
        CodexAppServerRequest request,
        long code,
        string message)
    {
        try
        {
            await connection.RespondErrorAsync(
                request, code, message, timeout: TimeSpan.FromMilliseconds(250), cancellationToken: CancellationToken.None);
        }
        catch { }
    }

    private static async Task IgnoreCancellationAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (ChannelClosedException) { }
    }

    private static T Deserialize<T>(JsonElement value, string method)
    {
        try { return value.Deserialize<T>(JsonOptions) ?? throw new JsonException(); }
        catch (JsonException exception)
        {
            throw new CodexAppServerProtocolException($"Codex app-server sent invalid '{method}' parameters.", exception);
        }
    }

    private static void ValidateScope(string actualThread, string actualTurn, string threadId, string turnId)
    {
        if (!string.Equals(RequireId(actualThread, "thread"), threadId, StringComparison.Ordinal)
            || !string.Equals(RequireId(actualTurn, "turn"), turnId, StringComparison.Ordinal))
            throw new CodexAppServerProtocolException("Codex app-server event scope did not match the active turn.");
    }

    private static string RequireMatchingId(string? actual, string expected, string label)
    {
        var value = RequireId(actual, label);
        if (!string.Equals(value, expected, StringComparison.Ordinal))
            throw new CodexAppServerProtocolException($"Codex app-server {label} ID did not match the request.");
        return value;
    }

    private static string RequireMatchingItemId(string? actual, string expected, string label)
    {
        if (actual is null) return expected;
        return RequireMatchingId(expected, actual, label);
    }

    private static string RequireId(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new CodexAppServerProtocolException($"Codex app-server {label} ID is missing or invalid.");
        return value;
    }

    private static async Task TryInterruptAsync(CodexAppServerConnection? connection, string? threadId, string? turnId)
    {
        if (connection is null || threadId is null || turnId is null) return;
        try
        {
            await connection.RequestAsync<CodexAppServerProtocol.TurnInterruptResponse>(
                CodexAppServerProtocol.TurnInterruptMethod,
                new CodexAppServerProtocol.TurnInterruptParams(threadId, turnId),
                TimeSpan.FromMilliseconds(250), CancellationToken.None);
        }
        catch { }
    }
}
