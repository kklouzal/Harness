using System.Text;
using System.Text.Json;

internal static class OpenAiChatStreamParser
{
    internal const int DefaultMaxStreamBytes = 1_048_576;
    internal const int MaxLineBytes = 262_144;
    internal const int MaxFrameBytes = 262_144;
    internal const int MaxToolCallFieldLength = HarnessProviderLimits.MaxToolCallIdLength;
    internal const int MaxToolArgumentsBytes = HarnessProviderLimits.MaxToolArgumentsBytes;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static async Task<ProviderTurn> ParseAsync(
        Stream stream,
        Func<string, CancellationToken, ValueTask>? onContentDelta = null,
        Func<string, CancellationToken, ValueTask>? onReasoningDelta = null,
        CancellationToken cancellationToken = default,
        Action<int>? onResponseBytes = null,
        int maxStreamBytes = DefaultMaxStreamBytes,
        string providerLabel = "llama.cpp",
        Func<ProviderToolCallStart, CancellationToken, ValueTask>? onToolCallStarted = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxStreamBytes);
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new List<ToolCallBuilder>();
        var frame = new StringBuilder();
        var lineBytes = new List<byte>(1024);
        var buffer = new byte[8_192];
        var totalBytes = 0;
        var state = new ParserState();

        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    if (!state.SawDone && lineBytes.Count != 0)
                    {
                        await ProcessLine(DecodeLine(lineBytes, providerLabel), frame, state, content, reasoning, calls, onContentDelta, onReasoningDelta, onToolCallStarted, cancellationToken, providerLabel);
                    }
                    break;
                }

                onResponseBytes?.Invoke(read);

                totalBytes += read;
                if (totalBytes > maxStreamBytes)
                    throw Protocol(providerLabel, $"response exceeded the {maxStreamBytes}-byte stream limit.");

                for (var index = 0; index < read; index++)
                {
                    var value = buffer[index];
                    if (state.SawDone)
                    {
                        if (value is not ((byte)'\r') and not ((byte)'\n'))
                            throw Protocol(providerLabel, "returned bytes after [DONE].");
                        continue;
                    }
                    if (value == (byte)'\n')
                    {
                        var line = DecodeLine(lineBytes, providerLabel);
                        lineBytes.Clear();
                        await ProcessLine(line, frame, state, content, reasoning, calls, onContentDelta, onReasoningDelta, onToolCallStarted, cancellationToken, providerLabel);
                    }
                    else
                    {
                        lineBytes.Add(value);
                        if (lineBytes.Count > MaxLineBytes)
                            throw Protocol(providerLabel, $"SSE line exceeded the {MaxLineBytes}-byte limit.");
                    }
                }
            }

            if (!state.SawDone) throw Protocol(providerLabel, "stream ended without [DONE].");
            if (!state.SawFinish) throw Protocol(providerLabel, "stream ended without a finish reason.");
            if (frame.Length != 0) throw Protocol(providerLabel, "returned an unterminated SSE frame.");

            if (state.FinishReason == "length")
                throw new ProviderCompletionLimitException(providerLabel, Partial(content, reasoning), state.Usage);

            var hasContent = content.Length != 0;
            var hasCalls = calls.Count != 0;
            if (hasCalls && state.FinishReason != "tool_calls")
                throw Protocol(providerLabel, "returned a finish reason inconsistent with tool calls.");
            if (!hasCalls && state.FinishReason != "stop")
                throw Protocol(providerLabel, "returned a finish reason inconsistent with terminal content.");

            var reasoningContent = reasoning.Length == 0 ? null : reasoning.ToString();
            var finishReason = state.FinishReason switch
            {
                "stop" => HarnessFinishReason.Completed,
                "tool_calls" => HarnessFinishReason.ToolCalls,
                _ => throw Protocol(providerLabel, "returned an unsupported finish reason.")
            };
            if (!hasCalls) return new ProviderTurn(
                content.ToString(), reasoningContent, [], finishReason, state.Usage);

            var result = new List<ProviderToolCall>(calls.Count);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var call in calls)
            {
                if (string.IsNullOrWhiteSpace(call.Id) || call.Type != "function" || string.IsNullOrWhiteSpace(call.Name))
                    throw Protocol(providerLabel, "returned an incomplete function tool call.");
                if (!ids.Add(call.Id)) throw Protocol(providerLabel, $"returned duplicate tool-call ID '{Bound(call.Id)}'.");
                result.Add(new ProviderToolCall(call.Id, call.Name, call.Arguments.ToString()));
            }
            return new ProviderTurn(
                hasContent ? content.ToString() : null, reasoningContent, result, finishReason, state.Usage);
        }
        catch (OperationCanceledException exception)
        {
            throw new ProviderStreamCanceledException(Partial(content, reasoning), exception, cancellationToken);
        }
        catch (ProviderProtocolViolationException exception)
        {
            throw new ProviderStreamProtocolException(exception.Message, Partial(content, reasoning), exception);
        }
    }

    private static PartialProviderTurn Partial(StringBuilder content, StringBuilder reasoning) =>
        new(content.Length == 0 ? null : content.ToString(), reasoning.Length == 0 ? null : reasoning.ToString());

    private static string DecodeLine(List<byte> bytes, string providerLabel)
    {
        if (bytes.Count > 0 && bytes[^1] == (byte)'\r') bytes.RemoveAt(bytes.Count - 1);
        try { return StrictUtf8.GetString(bytes.ToArray()); }
        catch (DecoderFallbackException) { throw Protocol(providerLabel, "returned invalid UTF-8 in its SSE stream."); }
    }

    private static async ValueTask ProcessLine(
        string line,
        StringBuilder frame,
        ParserState state,
        StringBuilder content,
        StringBuilder reasoning,
        List<ToolCallBuilder> calls,
        Func<string, CancellationToken, ValueTask>? onContentDelta,
        Func<string, CancellationToken, ValueTask>? onReasoningDelta,
        Func<ProviderToolCallStart, CancellationToken, ValueTask>? onToolCallStarted,
        CancellationToken cancellationToken,
        string providerLabel)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (state.SawDone)
        {
            if (line.Length != 0) throw Protocol(providerLabel, "returned data after [DONE].");
            return;
        }

        if (line.Length == 0)
        {
            if (frame.Length == 0) return;
            var data = frame.ToString();
            frame.Clear();
            if (data == "[DONE]")
            {
                state.SawDone = true;
                return;
            }
            await ParseChunk(data, state, content, reasoning, calls, onContentDelta, onReasoningDelta, onToolCallStarted, cancellationToken, providerLabel);
            return;
        }

        if (line[0] == ':') return;
        if (!line.StartsWith("data:", StringComparison.Ordinal))
            throw Protocol(providerLabel, "returned an unsupported SSE field.");
        var value = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
        if (frame.Length != 0) frame.Append('\n');
        frame.Append(value);
        if (Encoding.UTF8.GetByteCount(frame.ToString()) > MaxFrameBytes)
            throw Protocol(providerLabel, $"SSE frame exceeded the {MaxFrameBytes}-byte limit.");
    }

    private static async ValueTask ParseChunk(
        string json,
        ParserState state,
        StringBuilder content,
        StringBuilder reasoning,
        List<ToolCallBuilder> calls,
        Func<string, CancellationToken, ValueTask>? onContentDelta,
        Func<string, CancellationToken, ValueTask>? onReasoningDelta,
        Func<ProviderToolCallStart, CancellationToken, ValueTask>? onToolCallStarted,
        CancellationToken cancellationToken,
        string providerLabel)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            });
        }
        catch (JsonException exception) { throw Protocol(providerLabel, "returned invalid JSON in an SSE chunk.", exception); }
        using (document)
        {
            var root = document.RootElement;
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() > 1)
                throw Protocol(providerLabel, "returned an invalid streaming choices shape.");
            if (choices.GetArrayLength() == 0)
            {
                if (!state.SawFinish || state.Usage is not null || !root.TryGetProperty("usage", out var usage))
                    throw Protocol(providerLabel, "returned an invalid streaming choices shape or usage-only chunk.");
                state.Usage = ParseUsage(usage, providerLabel);
                return;
            }
            if (state.SawFinish) throw Protocol(providerLabel, "returned a choice chunk after its finish reason.");
            if (choices[0].ValueKind != JsonValueKind.Object)
                throw Protocol(providerLabel, "returned an invalid streaming choices shape.");
            if (root.TryGetProperty("usage", out _))
                throw Protocol(providerLabel, "returned usage on a choice streaming chunk.");
            var choice = choices[0];
            if (!choice.TryGetProperty("index", out var choiceIndex) || choiceIndex.ValueKind != JsonValueKind.Number
                || !choiceIndex.TryGetInt32(out var index) || index != 0)
                throw Protocol(providerLabel, "returned an unexpected streaming choice index.");
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                throw Protocol(providerLabel, "returned an invalid streaming delta.");

            if (delta.TryGetProperty("role", out var role))
            {
                if (role.ValueKind != JsonValueKind.String || role.GetString() != "assistant" || state.SawRole)
                    throw Protocol(providerLabel, "returned a duplicate or invalid streaming assistant role.");
                state.SawRole = true;
            }

            if (delta.TryGetProperty("content", out var contentValue) && contentValue.ValueKind != JsonValueKind.Null)
            {
                if (contentValue.ValueKind != JsonValueKind.String)
                    throw Protocol(providerLabel, "returned invalid streaming assistant content.");
                var value = contentValue.GetString()!;
                var valueBytes = Encoding.UTF8.GetByteCount(value);
                if (valueBytes > HarnessProviderLimits.MaxAssistantContentBytes - state.ContentBytes)
                    throw Protocol(providerLabel, $"assistant content exceeded the {HarnessProviderLimits.MaxAssistantContentBytes}-byte UTF-8 limit.");
                content.Append(value);
                state.ContentBytes += valueBytes;
                if (value.Length != 0 && onContentDelta is not null)
                    await onContentDelta(value, cancellationToken);
            }

            var hasReasoningContent = delta.TryGetProperty("reasoning_content", out var reasoningContentValue);
            var hasReasoning = delta.TryGetProperty("reasoning", out var reasoningValue);
            if (hasReasoningContent && hasReasoning)
                throw Protocol(providerLabel, "returned ambiguous streaming reasoning aliases.");
            if (hasReasoningContent) reasoningValue = reasoningContentValue;
            if ((hasReasoningContent || hasReasoning) && reasoningValue.ValueKind != JsonValueKind.Null)
            {
                if (reasoningValue.ValueKind != JsonValueKind.String)
                    throw Protocol(providerLabel, "returned invalid streaming reasoning content.");
                var value = reasoningValue.GetString()!;
                var valueBytes = Encoding.UTF8.GetByteCount(value);
                if (valueBytes > HarnessProviderLimits.MaxReasoningContentBytes - state.ReasoningBytes)
                    throw Protocol(providerLabel, $"reasoning content exceeded the {HarnessProviderLimits.MaxReasoningContentBytes}-byte UTF-8 limit.");
                reasoning.Append(value);
                state.ReasoningBytes += valueBytes;
                if (value.Length != 0 && onReasoningDelta is not null)
                    await onReasoningDelta(value, cancellationToken);
            }

            if (delta.TryGetProperty("tool_calls", out var toolCalls))
            {
                if (toolCalls.ValueKind != JsonValueKind.Array || toolCalls.GetArrayLength() == 0)
                    throw Protocol(providerLabel, "returned an invalid streaming tool_calls delta.");
                foreach (var item in toolCalls.EnumerateArray())
                {
                    var started = ParseToolCallDelta(item, calls, providerLabel);
                    if (started is not null && onToolCallStarted is not null)
                        await onToolCallStarted(started, cancellationToken);
                }
            }

            if (!choice.TryGetProperty("finish_reason", out var finish) || finish.ValueKind == JsonValueKind.Null) return;
            if (finish.ValueKind != JsonValueKind.String || state.SawFinish) throw Protocol(providerLabel, "returned a duplicate or invalid finish reason.");
            state.FinishReason = finish.GetString();
            if (state.FinishReason is not ("stop" or "tool_calls" or "length")) throw Protocol(providerLabel, "returned an unsupported finish reason.");
            state.SawFinish = true;
        }
    }

    private static ProviderUsage ParseUsage(JsonElement usage, string providerLabel)
    {
        if (usage.ValueKind != JsonValueKind.Object
            || !TryReadTokenCount(usage, "prompt_tokens", out var prompt)
            || !TryReadTokenCount(usage, "completion_tokens", out var completion)
            || !TryReadTokenCount(usage, "total_tokens", out var total))
            throw Protocol(providerLabel, "returned invalid token usage.");
        long expected;
        try { expected = checked(prompt + completion); }
        catch (OverflowException exception) { throw Protocol(providerLabel, "returned overflowing token usage.", exception); }
        if (total != expected) throw Protocol(providerLabel, "returned inconsistent token usage.");
        long? cachedPrompt = null;
        if (usage.TryGetProperty("prompt_tokens_details", out var details)
            && details.ValueKind is not JsonValueKind.Null)
        {
            if (details.ValueKind != JsonValueKind.Object
                || !TryReadTokenCount(details, "cached_tokens", out var cached)
                || cached > prompt)
                throw Protocol(providerLabel, "returned invalid cached token usage.");
            cachedPrompt = cached;
        }
        return new ProviderUsage(prompt, completion, total, cachedPrompt);
    }

    private static bool TryReadTokenCount(JsonElement usage, string name, out long value)
    {
        value = 0;
        return usage.TryGetProperty(name, out var token) && token.ValueKind == JsonValueKind.Number
            && token.TryGetInt64(out value) && value >= 0;
    }

    private static ProviderToolCallStart? ParseToolCallDelta(
        JsonElement item,
        List<ToolCallBuilder> calls,
        string providerLabel)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("index", out var indexValue)
            || indexValue.ValueKind != JsonValueKind.Number || !indexValue.TryGetInt32(out var index) || index < 0)
            throw Protocol(providerLabel, "returned a missing or invalid tool-call index.");
        if (index > calls.Count) throw Protocol(providerLabel, "returned an out-of-order tool-call index.");
        if (index == calls.Count) calls.Add(new ToolCallBuilder());
        var call = calls[index];

        if (item.TryGetProperty("id", out var id))
            SetStable(ref call.Id, ReadBoundedString(
                id, "tool-call ID", HarnessProviderLimits.MaxToolCallIdLength, providerLabel),
                "tool-call ID", providerLabel);
        if (item.TryGetProperty("type", out var type))
            SetStable(ref call.Type, ReadBoundedString(
                type, "tool-call type", MaxToolCallFieldLength, providerLabel),
                "tool-call type", providerLabel);
        if (call.Type is not null && call.Type != "function") throw Protocol(providerLabel, "returned an invalid tool-call type.");
        if (item.TryGetProperty("function", out var function))
        {
            if (function.ValueKind != JsonValueKind.Object) throw Protocol(providerLabel, "returned an invalid function tool-call delta.");
            if (function.TryGetProperty("name", out var name))
                SetStable(ref call.Name, ReadBoundedString(
                    name, "tool name", HarnessProviderLimits.MaxToolNameLength, providerLabel),
                    "tool name", providerLabel);
            if (function.TryGetProperty("arguments", out var arguments))
            {
                if (arguments.ValueKind != JsonValueKind.String) throw Protocol(providerLabel, "returned invalid tool arguments.");
                var fragment = arguments.GetString()!;
                var fragmentBytes = Encoding.UTF8.GetByteCount(fragment);
                if (fragmentBytes > MaxToolArgumentsBytes - call.ArgumentBytes)
                    throw Protocol(providerLabel, $"tool arguments exceeded the {MaxToolArgumentsBytes}-byte limit.");
                call.Arguments.Append(fragment);
                call.ArgumentBytes += fragmentBytes;
            }
        }

        if (call.StartPublished || call.Id is null || call.Type != "function" || call.Name is null)
            return null;
        call.StartPublished = true;
        return new ProviderToolCallStart(call.Id, call.Name);
    }

    private static string ReadBoundedString(
        JsonElement value,
        string field,
        int maxLength,
        string providerLabel)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw Protocol(providerLabel, $"returned a missing or invalid {field}.");
        var text = value.GetString()!;
        if (string.IsNullOrWhiteSpace(text) || text != text.Trim() || text.Length > maxLength)
            throw Protocol(providerLabel, $"returned a missing or invalid {field}.");
        return text;
    }

    private static void SetStable(ref string? current, string value, string field, string providerLabel)
    {
        if (current is not null && current != value) throw Protocol(providerLabel, $"changed a streaming {field}.");
        current ??= value;
    }

    private static ProviderProtocolViolationException Protocol(string providerLabel, string detail, Exception? inner = null) =>
        new($"{providerLabel} {detail}", inner);
    private static string Bound(string value) => value.Length <= 200 ? value : value[..200];

    private sealed class ParserState
    {
        internal bool SawDone;
        internal bool SawFinish;
        internal bool SawRole;
        internal string? FinishReason;
        internal ProviderUsage? Usage;
        internal int ContentBytes;
        internal int ReasoningBytes;
    }

    private sealed class ToolCallBuilder
    {
        internal string? Id;
        internal string? Type;
        internal string? Name;
        internal bool StartPublished;
        internal int ArgumentBytes;
        internal StringBuilder Arguments { get; } = new();
    }

    private sealed class ProviderProtocolViolationException(string message, Exception? innerException = null)
        : InvalidOperationException(message, innerException);

    internal sealed record ProviderTurn(
        string? Content,
        string? ReasoningContent,
        IReadOnlyList<ProviderToolCall> ToolCalls,
        HarnessFinishReason FinishReason,
        ProviderUsage? Usage);
    internal sealed record PartialProviderTurn(string? Content, string? ReasoningContent);
    internal interface IProviderStreamFailure
    {
        PartialProviderTurn PartialTurn { get; }
    }
    internal sealed class ProviderStreamProtocolException(
        string message,
        PartialProviderTurn partialTurn,
        Exception innerException) : ProviderProtocolException(
            message,
            innerException),
        IProviderStreamFailure, IHarnessProviderStreamFailure
    {
        public PartialProviderTurn PartialTurn { get; } = partialTurn;
        HarnessPartialTurn IHarnessProviderStreamFailure.PartialTurn =>
            new(PartialTurn.Content, PartialTurn.ReasoningContent);
    }
    internal sealed class ProviderStreamCanceledException(
            PartialProviderTurn partialTurn,
            Exception innerException,
            CancellationToken cancellationToken) : OperationCanceledException(
            "The provider stream was cancelled before it completed.", innerException, cancellationToken),
        IProviderStreamFailure, IHarnessProviderStreamFailure, IHarnessProviderStreamCancellation
    {
        public PartialProviderTurn PartialTurn { get; } = partialTurn;
        HarnessPartialTurn IHarnessProviderStreamFailure.PartialTurn =>
            new(PartialTurn.Content, PartialTurn.ReasoningContent);
    }
    internal sealed class ProviderCompletionLimitException : InvalidOperationException,
        IProviderStreamFailure, IHarnessCompletionLimitFailure
    {
        internal ProviderCompletionLimitException(PartialProviderTurn partialTurn, ProviderUsage? usage)
            : this("llama.cpp", partialTurn, usage) { }

        internal ProviderCompletionLimitException(
            string providerLabel,
            PartialProviderTurn partialTurn,
            ProviderUsage? usage)
            : base($"{providerLabel} exhausted its completion-token budget (finish_reason 'length').")
        {
            PartialTurn = partialTurn;
            Usage = usage;
        }

        public string FinishReason => "length";
        public PartialProviderTurn PartialTurn { get; }
        public ProviderUsage? Usage { get; }
        HarnessPartialTurn IHarnessProviderStreamFailure.PartialTurn =>
            new(PartialTurn.Content, PartialTurn.ReasoningContent);
        HarnessTurnUsage? IHarnessCompletionLimitFailure.Usage => Usage is null
            ? null
            : new(Usage.PromptTokens, Usage.CompletionTokens, Usage.CachedPromptTokens);
    }
    internal sealed record ProviderUsage(
        long PromptTokens,
        long CompletionTokens,
        long TotalTokens,
        long? CachedPromptTokens = null);
    internal sealed record ProviderToolCall(string Id, string Name, string ArgumentsJson);
    internal sealed record ProviderToolCallStart(string Id, string Name);
}
