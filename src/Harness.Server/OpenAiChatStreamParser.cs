using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;

internal enum OpenAiChatTelemetryDialect
{
    Standard,
    LlamaCpp,
    Vllm,
    TensorFold
}

internal static class OpenAiChatStreamParser
{
    internal const int DefaultMaxStreamBytes = 1_048_576;
    internal const int MaxLineBytes = 262_144;
    internal const int MaxFrameBytes = 262_144;
    internal const int MaxToolCallFieldLength = HarnessProviderLimits.MaxToolCallIdLength;
    internal const int MaxToolArgumentsBytes = HarnessProviderLimits.MaxToolArgumentsBytes;
    private static readonly JsonDocumentOptions ChunkJsonOptions = new()
    {
        AllowTrailingCommas = false,
        AllowDuplicateProperties = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 32
    };

    internal static async Task<ProviderTurn> ParseAsync(
        Stream stream,
        Func<string, CancellationToken, ValueTask>? onContentDelta = null,
        Func<string, CancellationToken, ValueTask>? onReasoningDelta = null,
        CancellationToken cancellationToken = default,
        Action<int>? onResponseBytes = null,
        int maxStreamBytes = DefaultMaxStreamBytes,
        string providerLabel = "llama.cpp",
        Func<ProviderToolCallStart, CancellationToken, ValueTask>? onToolCallStarted = null,
        Func<HarnessProviderProgress, CancellationToken, ValueTask>? onProviderProgress = null,
        OpenAiChatTelemetryDialect telemetryDialect = OpenAiChatTelemetryDialect.Standard,
        Func<double>? onFirstOutput = null,
        Func<HarnessToolCallDelta, CancellationToken, ValueTask>? onToolCallDelta = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxStreamBytes);
        // Content and reasoning accumulate in the markup normalizer, so the live
        // deltas, the turn and every partial turn derive from the same normalized text.
        var text = new ReasoningMarkupNormalizer(HarnessProviderLimits.MaxReasoningContentBytes,
            () => Protocol(providerLabel, $"reasoning content exceeded the {HarnessProviderLimits.MaxReasoningContentBytes}-byte UTF-8 limit."),
            serverOwnsMarkup: telemetryDialect == OpenAiChatTelemetryDialect.TensorFold);
        var calls = new List<ToolCallBuilder>();
        // The pending event's data as UTF-8, parsed in place: SSE lines are never
        // decoded to strings, so a chunk costs one copy into this buffer.
        var frame = new ArrayBufferWriter<byte>(1_024);
        var lineBytes = new List<byte>(1024);
        var buffer = new byte[8_192];
        var totalBytes = 0;
        var state = new ParserState();

        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or HttpRequestException)
                {
                    // Only transport reads belong to this boundary; subscriber failures
                    // must retain their original identity instead of blaming the provider.
                    throw new ProviderStreamUnavailableException(
                        $"{providerLabel} stream disconnected before it completed.",
                        Partial(text), exception);
                }
                if (read == 0)
                {
                    if (!state.SawDone && lineBytes.Count != 0
                        && AcceptLine(CollectionsMarshal.AsSpan(lineBytes), frame, state, providerLabel, cancellationToken))
                        await DispatchFrame(frame, state, text, calls, onContentDelta, onReasoningDelta, onToolCallStarted, onProviderProgress, telemetryDialect, cancellationToken, providerLabel, onFirstOutput, onToolCallDelta);
                    break;
                }

                onResponseBytes?.Invoke(read);

                if (read > maxStreamBytes - totalBytes)
                    throw Protocol(providerLabel, $"response exceeded the {maxStreamBytes}-byte stream limit.");
                totalBytes += read;

                // Scan whole line segments: a line inside this read is taken
                // straight from the buffer; only a line split across reads is
                // carried in lineBytes. Lines are processed in arrival order.
                for (var offset = 0; offset < read;)
                {
                    if (state.SawDone)
                    {
                        if (buffer.AsSpan(offset, read - offset).IndexOfAnyExcept((byte)'\r', (byte)'\n') >= 0)
                            throw Protocol(providerLabel, "returned bytes after [DONE].");
                        break;
                    }
                    var newline = buffer.AsSpan(offset, read - offset).IndexOf((byte)'\n');
                    var length = newline < 0 ? read - offset : newline;
                    if (length > MaxLineBytes - lineBytes.Count)
                        throw Protocol(providerLabel, $"SSE line exceeded the {MaxLineBytes}-byte limit.");
                    if (newline < 0)
                    {
                        lineBytes.AddRange(buffer.AsSpan(offset, length));
                        break;
                    }
                    bool frameComplete;
                    if (lineBytes.Count == 0)
                        frameComplete = AcceptLine(buffer.AsSpan(offset, length), frame, state, providerLabel, cancellationToken);
                    else
                    {
                        lineBytes.AddRange(buffer.AsSpan(offset, length));
                        frameComplete = AcceptLine(CollectionsMarshal.AsSpan(lineBytes), frame, state, providerLabel, cancellationToken);
                        lineBytes.Clear();
                    }
                    offset += length + 1;
                    if (frameComplete)
                        await DispatchFrame(frame, state, text, calls, onContentDelta, onReasoningDelta, onToolCallStarted, onProviderProgress, telemetryDialect, cancellationToken, providerLabel, onFirstOutput, onToolCallDelta);
                }
            }

            if (!state.SawDone) throw Protocol(providerLabel, "stream ended without [DONE].");
            if (!state.SawFinish) throw Protocol(providerLabel, "stream ended without a finish reason.");
            if (state.HasFrameData) throw Protocol(providerLabel, "returned an unterminated SSE frame.");

            // llama.cpp reports cache hits in its native timings even when its OpenAI
            // usage details omit cached_tokens.  Normalize that provider extension before
            // every terminal path so completion-limit failures retain the same neutral cache
            // telemetry as successful turns.
            if (telemetryDialect == OpenAiChatTelemetryDialect.LlamaCpp
                && state.Usage is { CachedPromptTokens: null } usage
                && state.ProviderMetrics?.CachedInputTokens is long cachedPromptTokens)
            {
                if (cachedPromptTokens > usage.PromptTokens)
                    throw Protocol(providerLabel, "returned invalid cached token usage.");
                state.Usage = usage with { CachedPromptTokens = cachedPromptTokens };
            }

            if (telemetryDialect == OpenAiChatTelemetryDialect.TensorFold)
                EnrichTensorFoldMetrics(state, providerLabel);

            if (state.FinishReason == "length")
            {
                throw new ProviderCompletionLimitException(providerLabel, Partial(text), state.Usage, state.ProviderMetrics,
                    calls.Select(Received).ToArray());
            }

            var hasCalls = calls.Count != 0;
            if (hasCalls && state.FinishReason != "tool_calls")
                throw Protocol(providerLabel, "returned a finish reason inconsistent with tool calls.");
            if (!hasCalls && state.FinishReason != "stop")
                throw Protocol(providerLabel, "returned a finish reason inconsistent with terminal content.");

            var emissions = new List<ReasoningMarkupNormalizer.Emission>();
            var normalized = text.Complete(emissions);
            await Publish(emissions, onContentDelta, onReasoningDelta, cancellationToken);
            var hasContent = normalized.Content.Length != 0;
            var reasoningContent = normalized.Reasoning;
            var finishReason = state.FinishReason switch
            {
                "stop" => HarnessFinishReason.Completed,
                "tool_calls" => HarnessFinishReason.ToolCalls,
                _ => throw Protocol(providerLabel, "returned an unsupported finish reason.")
            };
            if (!hasCalls) return new ProviderTurn(
                normalized.Content, reasoningContent, [], finishReason, state.Usage,
                state.ProviderMetrics);

            if (calls.Any(call => call.Type != "function")) throw Protocol(providerLabel, "returned an incomplete function tool call.");
            return new ProviderTurn(
                hasContent ? normalized.Content : null, reasoningContent, calls.Select(Received).ToArray(), finishReason,
                state.Usage, state.ProviderMetrics);
        }
        catch (OperationCanceledException exception)
        {
            throw new ProviderStreamCanceledException(Partial(text), exception, cancellationToken);
        }
        catch (ProviderProtocolViolationException exception)
        {
            throw new ProviderStreamProtocolException(exception.Message, Partial(text), exception);
        }
        catch (ProviderReportedErrorSignal signal)
        {
            throw new ProviderStreamErrorException(signal.Message, Partial(text));
        }
    }

    // A call without a usable ID gets one, and a call without a usable name keeps its place under a stand-in, so that Core can
    // answer every call the model wrote. Core also gives a repeated ID a new one.
    private static ProviderToolCall Received(ToolCallBuilder call) => new(call.Id ?? HarnessToolCall.NewCallId(), call.Name ?? HarnessToolCall.Unnamed,
        call.Oversized ? HarnessToolCall.OversizedArgumentsPlaceholder(call.ArgumentBytes) : call.Arguments.ToString(),
        call.Oversized ? call.ArgumentBytes : null);

    private static PartialProviderTurn Partial(ReasoningMarkupNormalizer text)
    {
        var interrupted = text.Interrupted();
        return new(interrupted.Content.Length == 0 ? null : interrupted.Content, interrupted.Reasoning);
    }

    private static async ValueTask Publish(
        List<ReasoningMarkupNormalizer.Emission> emissions,
        Func<string, CancellationToken, ValueTask>? onContentDelta,
        Func<string, CancellationToken, ValueTask>? onReasoningDelta,
        CancellationToken cancellationToken)
    {
        foreach (var emission in emissions)
        {
            var subscriber = emission.Reasoning ? onReasoningDelta : onContentDelta;
            if (subscriber is not null) await subscriber(emission.Text, cancellationToken);
        }
        emissions.Clear();
    }

    // One SSE line (without its newline). Returns true when a blank line ends an
    // event that carried data, which is then in frame. Lines must be strict UTF-8,
    // so every byte the parser keeps or decodes later is valid.
    private static bool AcceptLine(
        ReadOnlySpan<byte> line,
        ArrayBufferWriter<byte> frame,
        ParserState state,
        string providerLabel,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (line.Length > 0 && line[^1] == (byte)'\r') line = line[..^1];
        if (!Utf8.IsValid(line)) throw Protocol(providerLabel, "returned invalid UTF-8 in its SSE stream.");
        if (state.SawDone)
        {
            if (line.Length != 0) throw Protocol(providerLabel, "returned data after [DONE].");
            return false;
        }

        if (line.Length == 0) return state.HasFrameData;
        if (line[0] == (byte)':') return false;
        if (!line.StartsWith("data:"u8))
            throw Protocol(providerLabel, "returned an unsupported SSE field.");
        var value = line.Length > 5 && line[5] == (byte)' ' ? line[6..] : line[5..];
        // Count only this value and the exact SSE inter-line newline, before
        // growing the frame; never recount the accumulated payload.
        var separatorBytes = state.HasFrameData ? 1 : 0;
        if (value.Length > MaxFrameBytes - frame.WrittenCount - separatorBytes)
            throw Protocol(providerLabel, $"SSE frame exceeded the {MaxFrameBytes}-byte limit.");
        if (state.HasFrameData) frame.Write("\n"u8);
        frame.Write(value);
        state.HasFrameData = true;
        return false;
    }

    private static async ValueTask DispatchFrame(
        ArrayBufferWriter<byte> frame,
        ParserState state,
        ReasoningMarkupNormalizer text,
        List<ToolCallBuilder> calls,
        Func<string, CancellationToken, ValueTask>? onContentDelta,
        Func<string, CancellationToken, ValueTask>? onReasoningDelta,
        Func<ProviderToolCallStart, CancellationToken, ValueTask>? onToolCallStarted,
        Func<HarnessProviderProgress, CancellationToken, ValueTask>? onProviderProgress,
        OpenAiChatTelemetryDialect telemetryDialect,
        CancellationToken cancellationToken,
        string providerLabel,
        Func<double>? onFirstOutput,
        Func<HarnessToolCallDelta, CancellationToken, ValueTask>? onToolCallDelta)
    {
        state.HasFrameData = false;
        try
        {
            if (frame.WrittenSpan.SequenceEqual("[DONE]"u8))
            {
                state.SawDone = true;
                return;
            }
            // The document reads the frame in place, so the frame is reset only after it is disposed.
            await ParseChunk(frame.WrittenMemory, state, text, calls, onContentDelta,
                onReasoningDelta, onToolCallStarted, onProviderProgress,
                telemetryDialect, cancellationToken, providerLabel, onFirstOutput, onToolCallDelta);
        }
        finally { frame.ResetWrittenCount(); }
    }

    private static async ValueTask ParseChunk(
        ReadOnlyMemory<byte> json,
        ParserState state,
        ReasoningMarkupNormalizer text,
        List<ToolCallBuilder> calls,
        Func<string, CancellationToken, ValueTask>? onContentDelta,
        Func<string, CancellationToken, ValueTask>? onReasoningDelta,
        Func<ProviderToolCallStart, CancellationToken, ValueTask>? onToolCallStarted,
        Func<HarnessProviderProgress, CancellationToken, ValueTask>? onProviderProgress,
        OpenAiChatTelemetryDialect telemetryDialect,
        CancellationToken cancellationToken,
        string providerLabel,
        Func<double>? onFirstOutput,
        Func<HarnessToolCallDelta, CancellationToken, ValueTask>? onToolCallDelta)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, ChunkJsonOptions);
        }
        catch (JsonException exception) { throw Protocol(providerLabel, "returned invalid JSON in an SSE chunk.", exception); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw Protocol(providerLabel, "returned an invalid streaming chunk shape.");
            // OpenAI-compatible servers end an accepted stream with an error event
            // (TensorFold: `data: {"error":{...}}` then [DONE]) instead of a finish.
            if (TryGetUniqueProperty(root, "error", providerLabel, out var reportedError)
                && reportedError.ValueKind != JsonValueKind.Null)
                throw new ProviderReportedErrorSignal(ReportedErrorMessage(reportedError, providerLabel));
            var frameMetrics = ParseProviderMetrics(root, state, telemetryDialect, providerLabel);
            if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() > 1)
                throw Protocol(providerLabel, "returned an invalid streaming choices shape.");
            // vLLM ends with a usage-only chunk whose choices are empty; a gateway in front of it (LiteLLM) sends the same
            // chunk with one empty choice. After the finish, a choice that carries nothing is that usage chunk.
            if (choices.GetArrayLength() == 0 || state.SawFinish && IsEmptyTrailingChoice(choices[0]))
            {
                if (!state.SawFinish || state.Usage is not null || !root.TryGetProperty("usage", out var usage))
                    throw Protocol(providerLabel, "returned an invalid streaming choices shape or usage-only chunk.");
                state.Usage = ParseUsage(usage, telemetryDialect, providerLabel);
                if (telemetryDialect == OpenAiChatTelemetryDialect.TensorFold)
                    state.TensorFoldUsageMetrics = frameMetrics;
                return;
            }
            if (state.SawFinish) throw Protocol(providerLabel, "returned a choice chunk after its finish reason.");
            if (choices[0].ValueKind != JsonValueKind.Object)
                throw Protocol(providerLabel, "returned an invalid streaming choices shape.");
            var choice = choices[0];
            if (root.TryGetProperty("usage", out var choiceUsage)
                && choiceUsage.ValueKind != JsonValueKind.Null)
            {
                // TensorFold includes final usage and native timings in the
                // terminal choice frame rather than a separate usage-only frame.
                if (telemetryDialect != OpenAiChatTelemetryDialect.TensorFold)
                    throw Protocol(providerLabel, "returned usage on a choice streaming chunk.");
                if (state.Usage is not null
                    || !choice.TryGetProperty("finish_reason", out var terminal)
                    || terminal.ValueKind != JsonValueKind.String
                    || terminal.GetString() is not ("stop" or "length" or "tool_calls"))
                    throw Protocol(providerLabel, "returned usage on a nonterminal choice streaming chunk.");
                state.Usage = ParseUsage(choiceUsage, telemetryDialect, providerLabel);
                state.TensorFoldUsageMetrics = frameMetrics;
            }
            if (!choice.TryGetProperty("index", out var choiceIndex) || choiceIndex.ValueKind != JsonValueKind.Number
                || !choiceIndex.TryGetInt32(out var index) || index != 0)
                throw Protocol(providerLabel, "returned an unexpected streaming choice index.");
            if (!choice.TryGetProperty("delta", out var delta) || delta.ValueKind != JsonValueKind.Object)
                throw Protocol(providerLabel, "returned an invalid streaming delta.");

            var isPromptProgress = false;
            if (root.TryGetProperty("prompt_progress", out var promptProgress))
            {
                if (telemetryDialect is not (OpenAiChatTelemetryDialect.LlamaCpp or OpenAiChatTelemetryDialect.TensorFold))
                    throw Protocol(providerLabel, "returned unsupported prompt progress.");
                var progress = ParsePromptProgress(promptProgress, state, providerLabel);
                if (text.ReceivedOutput || calls.Count != 0
                    || state.FinishReason is not null || HasOutputDelta(delta)
                    || !choice.TryGetProperty("finish_reason", out var progressFinish)
                    || progressFinish.ValueKind != JsonValueKind.Null)
                    throw Protocol(providerLabel, "mixed prompt progress with generated output.");
                isPromptProgress = true;
                if (onProviderProgress is not null)
                    await onProviderProgress(progress, cancellationToken);
            }

            if (delta.TryGetProperty("role", out var role))
            {
                if (role.ValueKind != JsonValueKind.String || ReadText(role, providerLabel, "assistant role") != "assistant"
                    || state.SawRole && !isPromptProgress)
                    throw Protocol(providerLabel, "returned a duplicate or invalid streaming assistant role.");
                if (!isPromptProgress) state.SawRole = true;
            }

            if (delta.TryGetProperty("content", out var contentValue) && contentValue.ValueKind != JsonValueKind.Null)
            {
                if (contentValue.ValueKind != JsonValueKind.String)
                    throw Protocol(providerLabel, "returned invalid streaming assistant content.");
                var value = ReadText(contentValue, providerLabel, "assistant content");
                var valueBytes = Encoding.UTF8.GetByteCount(value);
                if (valueBytes > HarnessProviderLimits.MaxAssistantContentBytes - state.ContentBytes)
                    throw Protocol(providerLabel, $"assistant content exceeded the {HarnessProviderLimits.MaxAssistantContentBytes}-byte UTF-8 limit.");
                state.ContentBytes += valueBytes;
                if (value.Length != 0) ObserveFirstOutput(state, onFirstOutput);
                text.AppendContent(value, state.Emissions);
                await Publish(state.Emissions, onContentDelta, onReasoningDelta, cancellationToken);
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
                var value = ReadText(reasoningValue, providerLabel, "reasoning content");
                // The normalizer enforces the reasoning limit, including reasoning
                // recovered from content, before keeping any of it.
                text.AppendReasoning(value, state.Emissions);
                if (value.Length != 0) ObserveFirstOutput(state, onFirstOutput);
                await Publish(state.Emissions, onContentDelta, onReasoningDelta, cancellationToken);
            }

            // vLLM's tool parsers send "tool_calls": [] (and some servers null) in deltas that carry no call
            // fragment; both mean nothing in this delta, as an absent field does.
            if (delta.TryGetProperty("tool_calls", out var toolCalls) && toolCalls.ValueKind != JsonValueKind.Null
                && !(toolCalls.ValueKind == JsonValueKind.Array && toolCalls.GetArrayLength() == 0))
            {
                if (toolCalls.ValueKind != JsonValueKind.Array)
                    throw Protocol(providerLabel, "returned an invalid streaming tool_calls delta.");
                foreach (var item in toolCalls.EnumerateArray())
                {
                    var started = ParseToolCallDelta(item, calls, providerLabel, out var hasOutput, out var piece);
                    if (hasOutput) ObserveFirstOutput(state, onFirstOutput);
                    if (onToolCallDelta is not null) await onToolCallDelta(piece, cancellationToken);
                    if (started is not null && onToolCallStarted is not null)
                        await onToolCallStarted(started, cancellationToken);
                }
            }

            if (!choice.TryGetProperty("finish_reason", out var finish) || finish.ValueKind == JsonValueKind.Null) return;
            if (finish.ValueKind != JsonValueKind.String || state.SawFinish) throw Protocol(providerLabel, "returned a duplicate or invalid finish reason.");
            state.FinishReason = ReadText(finish, providerLabel, "finish reason");
            if (state.FinishReason is not ("stop" or "tool_calls" or "length")) throw Protocol(providerLabel, "returned an unsupported finish reason.");
            state.SawFinish = true;
        }
    }

    private static bool IsEmptyTrailingChoice(JsonElement choice)
    {
        if (choice.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in choice.EnumerateObject())
        {
            var empty = property.Name switch
            {
                "index" => property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var index) && index == 0,
                "delta" => property.Value.ValueKind == JsonValueKind.Null || property.Value.ValueKind == JsonValueKind.Object
                    && property.Value.EnumerateObject().All(field => field.Value.ValueKind == JsonValueKind.Null),
                "finish_reason" or "logprobs" or "stop_reason" => property.Value.ValueKind == JsonValueKind.Null,
                _ => false
            };
            if (!empty) return false;
        }
        return true;
    }

    private static bool HasOutputDelta(JsonElement delta) =>
        HasNonNullProperty(delta, "content")
        || HasNonNullProperty(delta, "reasoning_content")
        || HasNonNullProperty(delta, "reasoning")
        || delta.TryGetProperty("tool_calls", out _);

    private static bool HasNonNullProperty(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property)
        && property.ValueKind != JsonValueKind.Null;

    private static HarnessProviderProgress ParsePromptProgress(
        JsonElement value,
        ParserState state,
        string providerLabel)
    {
        if (value.ValueKind != JsonValueKind.Object
            || !TryReadNonnegativeInt64(value, "total", out var total, providerLabel)
            || !TryReadNonnegativeInt64(value, "cache", out var cached, providerLabel)
            || !TryReadNonnegativeInt64(value, "processed", out var processed, providerLabel)
            || !TryReadNonnegativeDouble(value, "time_ms", out var elapsed, providerLabel))
            throw Protocol(providerLabel, "returned invalid prompt progress.");
        HarnessProviderProgress progress;
        try
        {
            progress = ProviderTelemetryContract.ValidateProgress(new(
                HarnessProviderProgressPhase.InputProcessing,
                total, cached, processed, elapsed));
        }
        catch (ProviderProtocolException exception)
        {
            throw Protocol(providerLabel, "returned invalid prompt progress.", exception);
        }
        if (state.LastProgress is { } previous
            && (progress.TotalInputTokens != previous.TotalInputTokens
                || progress.CachedInputTokens < previous.CachedInputTokens
                || progress.ProcessedInputTokens < previous.ProcessedInputTokens
                || progress.ElapsedMilliseconds < previous.ElapsedMilliseconds))
            throw Protocol(providerLabel, "returned regressing prompt progress.");
        state.LastProgress = progress;
        return progress;
    }

    /// <summary>
    /// A non-streaming reply's cache counts and native timings: the same usage details and per-dialect blocks a stream's
    /// final frame carries (TensorFold's <c>providerone</c> or <c>tensorfold</c>, llama.cpp's <c>timings</c>, vLLM's <c>metrics</c>), read by the
    /// same parsers and refused on the same terms. Prompt and completion counts stay with the reply's own envelope reader.
    /// </summary>
    internal static (long? CachedPromptTokens, long? CacheWritePromptTokens, HarnessProviderMetrics? Metrics) ReadCompletionTelemetry(
        JsonElement root, OpenAiChatTelemetryDialect telemetryDialect, string providerLabel)
    {
        try
        {
            var state = new ParserState();
            var metrics = ParseProviderMetrics(root, state, telemetryDialect, providerLabel);
            if (TryGetUniqueProperty(root, "usage", providerLabel, out var usage) && usage.ValueKind != JsonValueKind.Null)
                state.Usage = ParseUsage(usage, telemetryDialect, providerLabel);
            if (telemetryDialect == OpenAiChatTelemetryDialect.TensorFold)
            {
                state.TensorFoldUsageMetrics = metrics;
                EnrichTensorFoldMetrics(state, providerLabel);
            }
            if (telemetryDialect == OpenAiChatTelemetryDialect.LlamaCpp
                && state.Usage is { CachedPromptTokens: null } reported
                && state.ProviderMetrics?.CachedInputTokens is long cachedPromptTokens)
            {
                if (cachedPromptTokens > reported.PromptTokens)
                    throw Protocol(providerLabel, "returned invalid cached token usage.");
                state.Usage = reported with { CachedPromptTokens = cachedPromptTokens };
            }
            return (state.Usage?.CachedPromptTokens, state.Usage?.CacheWritePromptTokens, state.ProviderMetrics);
        }
        catch (ProviderProtocolViolationException exception)
        {
            throw new ProviderProtocolException(exception.Message, exception);
        }
    }

    private static HarnessProviderMetrics? ParseProviderMetrics(
        JsonElement root,
        ParserState state,
        OpenAiChatTelemetryDialect telemetryDialect,
        string providerLabel)
    {
        HarnessProviderMetrics? metrics = telemetryDialect switch
        {
            OpenAiChatTelemetryDialect.LlamaCpp
                when TryGetUniqueProperty(root, "timings", providerLabel, out var timings) =>
                ParseLlamaCppMetrics(timings, providerLabel),
            OpenAiChatTelemetryDialect.Vllm
                when TryGetUniqueProperty(root, "metrics", providerLabel, out var reported) =>
                ParseVllmMetrics(reported, providerLabel),
            OpenAiChatTelemetryDialect.TensorFold
                when TryGetUniqueProperty(root, "providerone", providerLabel, out var tensorFold)
                    || TryGetUniqueProperty(root, "tensorfold", providerLabel, out tensorFold) =>
                ParseTensorFoldMetrics(tensorFold, providerLabel),
            _ => null
        };
        if (metrics is not null)
        {
            try
            {
                state.ProviderMetrics = ProviderTelemetryContract.ValidateMetrics(metrics);
            }
            catch (ProviderProtocolException exception)
            {
                throw Protocol(providerLabel, "returned invalid performance metrics.", exception);
            }
        }
        return metrics;
    }

    private static void ObserveFirstOutput(ParserState state, Func<double>? observer)
    {
        if (observer is null || state.ClientTimeToFirstTokenMilliseconds is not null) return;
        var elapsed = observer();
        if (!double.IsFinite(elapsed) || elapsed < 0)
            throw new InvalidOperationException("Client first-output timing was invalid.");
        state.ClientTimeToFirstTokenMilliseconds = elapsed;
    }

    private static void EnrichTensorFoldMetrics(ParserState state, string providerLabel)
    {
        if (state.ProviderMetrics is null && state.Usage is null
            && state.ClientTimeToFirstTokenMilliseconds is null) return;
        var usage = state.Usage;
        // Native phase durations can precede usage in some streams. Preserve
        // them, but derive rates only from a usage-bearing event's own durations.
        var paired = state.TensorFoldUsageMetrics;
        var metrics = (state.ProviderMetrics ?? new HarnessProviderMetrics()) with
        {
            InputTokens = usage?.PromptTokens,
            CachedInputTokens = usage?.CachedPromptTokens,
            OutputTokens = usage?.CompletionTokens,
            ClientTimeToFirstTokenMilliseconds = state.ClientTimeToFirstTokenMilliseconds,
            DerivedInputTokensPerSecond = usage?.CachedPromptTokens is long cached
                ? ProviderTelemetryContract.PhaseAverage(usage.PromptTokens - cached, paired?.InputProcessingMilliseconds)
                : null,
            DerivedOutputTokensPerSecond = usage is not null
                ? ProviderTelemetryContract.PhaseAverage(usage.CompletionTokens, paired?.GenerationMilliseconds)
                : null
        };
        try { state.ProviderMetrics = ProviderTelemetryContract.ValidateMetrics(metrics); }
        catch (ProviderProtocolException exception)
        {
            throw Protocol(providerLabel, "returned invalid performance metrics.", exception);
        }
    }

    // TensorFold's native per-request block (seconds). Stats v2 adds the
    // arrival-based ttft_s, the queue wait and request preparation; earlier
    // servers omit them, which leaves those measurements unknown.
    private static HarnessProviderMetrics? ParseTensorFoldMetrics(JsonElement value, string providerLabel)
    {
        if (value.ValueKind != JsonValueKind.Object
            || !TryReadOptionalNonnegativeDouble(value, "prefill_s", out var prefill, providerLabel)
            || !TryReadOptionalNonnegativeDouble(value, "decode_s", out var decode, providerLabel)
            || !TryReadOptionalNonnegativeDouble(value, "decode_tps", out var throughput, providerLabel)
            || !TryReadOptionalNonnegativeDouble(value, "ttft_s", out var firstToken, providerLabel)
            || !TryReadOptionalNonnegativeDouble(value, "queue_s", out var queue, providerLabel)
            || !TryReadOptionalNonnegativeDouble(value, "prepare_s", out var preparation, providerLabel))
            throw Protocol(providerLabel, "returned invalid TensorFold performance metrics.");
        if (prefill is null && decode is null && throughput is null
            && firstToken is null && queue is null && preparation is null) return null;
        return new(TimeToFirstTokenMilliseconds: firstToken * 1000,
            QueueTimeMilliseconds: queue * 1000,
            InputProcessingMilliseconds: prefill * 1000,
            GenerationMilliseconds: decode * 1000, OutputTokensPerSecond: throughput,
            InputPreparationMilliseconds: preparation * 1000);
    }

    internal const int MaxReportedErrorCharacters = 512;

    // The error event is provider-authored diagnostic text: keep its message,
    // type and code bounded, never the rest of the event body.
    private static string ReportedErrorMessage(JsonElement error, string providerLabel)
    {
        string? detail = null, type = null, code = null;
        if (error.ValueKind == JsonValueKind.String) detail = DiagnosticText(error, MaxReportedErrorCharacters);
        else if (error.ValueKind == JsonValueKind.Object)
        {
            if (TryGetUniqueProperty(error, "message", providerLabel, out var message))
                detail = DiagnosticText(message, MaxReportedErrorCharacters);
            if (TryGetUniqueProperty(error, "type", providerLabel, out var kind))
                type = DiagnosticText(kind, 64);
            if (TryGetUniqueProperty(error, "code", providerLabel, out var reported))
                code = reported.ValueKind == JsonValueKind.Number && reported.TryGetInt64(out var number)
                    ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : DiagnosticText(reported, 64);
        }
        var classification = (type, code) switch
        {
            (null, null) => "",
            (not null, null) => $" ({type})",
            (null, not null) => $" ({code})",
            _ => $" ({type}, {code})"
        };
        return detail is null
            ? $"{providerLabel} reported a stream error{classification}."
            : $"{providerLabel} reported a stream error{classification}: {detail}";
    }

    private static string? DiagnosticText(JsonElement value, int maximum)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        string? text;
        try { text = value.GetString(); }
        catch (InvalidOperationException) { return null; } // an escaped lone surrogate
        // Trimmed text starts with a non-space character that bounding keeps.
        return string.IsNullOrWhiteSpace(text) ? null : TextBounds.BoundDiagnostic(text.Trim(), maximum);
    }

    private static HarnessProviderMetrics? ParseLlamaCppMetrics(
        JsonElement value,
        string providerLabel)
    {
        if (value.ValueKind != JsonValueKind.Object
            || !TryReadNonnegativeInt64(value, "cache_n", out var cached, providerLabel)
            || !TryReadNonnegativeInt64(value, "prompt_n", out var prompt, providerLabel)
            || !TryReadNonnegativeDouble(value, "prompt_ms", out var promptMilliseconds, providerLabel)
            || !TryReadOptionalNonnegativeDouble(
                value, "prompt_per_second", out var promptPerSecond, providerLabel)
            || !TryReadNonnegativeInt64(value, "predicted_n", out var predicted, providerLabel)
            || !TryReadNonnegativeDouble(
                value, "predicted_ms", out var predictedMilliseconds, providerLabel)
            || !TryReadOptionalNonnegativeDouble(
                value, "predicted_per_second", out var predictedPerSecond, providerLabel))
            throw Protocol(providerLabel, "returned invalid performance timings.");
        long totalInput;
        try
        {
            totalInput = checked(cached + prompt);
        }
        catch (OverflowException exception)
        {
            throw Protocol(providerLabel, "returned overflowing performance timings.", exception);
        }
        if (totalInput == 0 && predicted == 0
            && promptMilliseconds == 0 && predictedMilliseconds == 0
            && promptPerSecond is null && predictedPerSecond is null)
            return null;
        return new HarnessProviderMetrics(
            InputTokens: totalInput,
            CachedInputTokens: cached,
            OutputTokens: predicted,
            InputProcessingMilliseconds: promptMilliseconds,
            GenerationMilliseconds: predictedMilliseconds,
            InputTokensPerSecond: promptPerSecond,
            OutputTokensPerSecond: predictedPerSecond);
    }

    private static HarnessProviderMetrics? ParseVllmMetrics(
        JsonElement value,
        string providerLabel)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.Object
            || !TryReadOptionalNonnegativeDouble(
                value, "time_to_first_token_ms", out var timeToFirstToken, providerLabel)
            || !TryReadOptionalNonnegativeDouble(
                value, "generation_time_ms", out var generation, providerLabel)
            || !TryReadOptionalNonnegativeDouble(
                value, "queue_time_ms", out var queue, providerLabel)
            || !TryReadOptionalNonnegativeDouble(
                value, "mean_itl_ms", out var meanInterTokenLatency, providerLabel)
            || !TryReadOptionalNonnegativeDouble(
                value, "tokens_per_second", out var tokensPerSecond, providerLabel))
            throw Protocol(providerLabel, "returned invalid performance metrics.");
        if (timeToFirstToken is null && generation is null && queue is null
            && meanInterTokenLatency is null && tokensPerSecond is null)
            return null;
        return new HarnessProviderMetrics(
            TimeToFirstTokenMilliseconds: timeToFirstToken,
            QueueTimeMilliseconds: queue,
            GenerationMilliseconds: generation,
            MeanInterTokenLatencyMilliseconds: meanInterTokenLatency,
            OverallOutputTokensPerSecond: tokensPerSecond);
    }

    private static bool TryReadNonnegativeInt64(
        JsonElement value,
        string name,
        out long result,
        string providerLabel)
    {
        result = 0;
        return TryGetUniqueProperty(value, name, providerLabel, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetInt64(out result)
            && result >= 0;
    }

    private static bool TryReadNonnegativeDouble(
        JsonElement value,
        string name,
        out double result,
        string providerLabel)
    {
        result = 0;
        return TryGetUniqueProperty(value, name, providerLabel, out var property)
            && property.ValueKind == JsonValueKind.Number
            && property.TryGetDouble(out result)
            && double.IsFinite(result)
            && result >= 0;
    }

    private static bool TryReadOptionalNonnegativeDouble(
        JsonElement value,
        string name,
        out double? result,
        string providerLabel)
    {
        result = null;
        if (!TryGetUniqueProperty(value, name, providerLabel, out var property)) return true;
        if (property.ValueKind == JsonValueKind.Null) return true;
        if (property.ValueKind != JsonValueKind.Number
            || !property.TryGetDouble(out var number)
            || !double.IsFinite(number)
            || number < 0)
            return false;
        result = number;
        return true;
    }

    private static bool TryGetUniqueProperty(
        JsonElement value,
        string name,
        string providerLabel,
        out JsonElement result)
    {
        result = default;
        var found = false;
        foreach (var property in value.EnumerateObject())
        {
            if (property.Name != name) continue;
            if (found)
                throw Protocol(providerLabel, $"returned duplicate '{name}' telemetry.");
            result = property.Value;
            found = true;
        }
        return found;
    }

    private static ProviderUsage ParseUsage(
        JsonElement usage,
        OpenAiChatTelemetryDialect telemetryDialect,
        string providerLabel)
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
        long? cacheWritePrompt = null;
        if (usage.TryGetProperty("prompt_tokens_details", out var details)
            && details.ValueKind is not JsonValueKind.Null)
        {
            if (details.ValueKind != JsonValueKind.Object)
                throw Protocol(providerLabel, "returned invalid cached token usage.");
            if (details.TryGetProperty("cached_tokens", out var cachedToken)
                && cachedToken.ValueKind is not JsonValueKind.Null)
            {
                if (!TryReadTokenCount(details, "cached_tokens", out var cached)
                    || cached > prompt)
                    throw Protocol(providerLabel, "returned invalid cached token usage.");
                cachedPrompt = cached;
            }
            // vLLM 0.27.1 names newly populated APC tokens differently from
            // the OpenAI usage shape; normalize that provider detail here.
            var cacheWriteField = telemetryDialect == OpenAiChatTelemetryDialect.Vllm
                ? "created_cache_tokens"
                : "cache_write_tokens";
            if (details.TryGetProperty(cacheWriteField, out var cacheWriteToken)
                && cacheWriteToken.ValueKind is not JsonValueKind.Null)
            {
                if (!TryReadTokenCount(details, cacheWriteField, out var cacheWrite)
                    || cacheWrite > prompt)
                    throw Protocol(providerLabel, "returned invalid cache-write token usage.");
                cacheWritePrompt = cacheWrite;
            }
        }
        return new ProviderUsage(prompt, completion, total, cachedPrompt, cacheWritePrompt);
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
        string providerLabel,
        out bool hasOutput,
        out HarnessToolCallDelta piece)
    {
        hasOutput = false;
        var written = "";
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("index", out var indexValue)
            || indexValue.ValueKind != JsonValueKind.Number || !indexValue.TryGetInt32(out var index) || index < 0)
            throw Protocol(providerLabel, "returned a missing or invalid tool-call index.");
        if (index > calls.Count) throw Protocol(providerLabel, "returned an out-of-order tool-call index.");
        if (index == calls.Count) calls.Add(new ToolCallBuilder());
        var call = calls[index];

        // A continuation delta may repeat id, type and name as JSON null (vLLM does): absent, not a change.
        // An ID or a name that cannot be kept (a model can write either) counts as absent too: see Received.
        if (item.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null
            && ReadIdentity(id, "tool-call ID", HarnessProviderLimits.MaxToolCallIdLength, providerLabel) is { } identity)
            SetStable(ref call.Id, identity, "tool-call ID", providerLabel);
        if (item.TryGetProperty("type", out var type) && type.ValueKind != JsonValueKind.Null)
            SetStable(ref call.Type, ReadBoundedString(
                type, "tool-call type", MaxToolCallFieldLength, providerLabel),
                "tool-call type", providerLabel);
        if (call.Type is not null && call.Type != "function") throw Protocol(providerLabel, "returned an invalid tool-call type.");
        if (item.TryGetProperty("function", out var function) && function.ValueKind != JsonValueKind.Null)
        {
            if (function.ValueKind != JsonValueKind.Object) throw Protocol(providerLabel, "returned an invalid function tool-call delta.");
            if (function.TryGetProperty("name", out var name) && name.ValueKind != JsonValueKind.Null)
            {
                if (ReadIdentity(name, "tool name", HarnessProviderLimits.MaxToolNameLength, providerLabel) is { } named)
                    SetStable(ref call.Name, named, "tool name", providerLabel);
                hasOutput = true;
            }
            if (function.TryGetProperty("arguments", out var arguments) && arguments.ValueKind != JsonValueKind.Null)
            {
                if (arguments.ValueKind != JsonValueKind.String) throw Protocol(providerLabel, "returned invalid tool arguments.");
                var fragment = ReadText(arguments, providerLabel, "tool arguments");
                var fragmentBytes = Encoding.UTF8.GetByteCount(fragment);
                if (call.Oversized || fragmentBytes > MaxToolArgumentsBytes - call.ArgumentBytes)
                {
                    // The call itself is well-formed; only its arguments exceed what
                    // Harness keeps. Count the remaining bytes (the stream limit bounds
                    // them), retain none, and let Core return an actionable receipt.
                    call.Oversized = true;
                    call.Arguments.Clear();
                }
                else call.Arguments.Append(fragment);
                call.ArgumentBytes += fragmentBytes;
                hasOutput |= fragment.Length != 0;
                written = fragment;
            }
        }
        piece = new(index, call.Id, call.Name, written);

        if (call.StartPublished || call.Id is null || call.Type != "function" || call.Name is null)
            return null;
        call.StartPublished = true;
        // A repeated ID is announced once; Core tells the calls apart when it takes the reply.
        return calls.Any(other => !ReferenceEquals(other, call) && other.StartPublished && other.Id == call.Id)
            ? null : new ProviderToolCallStart(call.Id, call.Name);
    }

    private static string? ReadIdentity(JsonElement value, string field, int maxLength, string providerLabel)
    {
        if (value.ValueKind != JsonValueKind.String) throw Protocol(providerLabel, $"returned a missing or invalid {field}.");
        var text = ReadText(value, providerLabel, field).Trim();
        return text.Length is 0 || text.Length > maxLength ? null : text;
    }

    private static string ReadBoundedString(
        JsonElement value,
        string field,
        int maxLength,
        string providerLabel)
    {
        if (value.ValueKind != JsonValueKind.String)
            throw Protocol(providerLabel, $"returned a missing or invalid {field}.");
        var text = ReadText(value, providerLabel, field);
        if (string.IsNullOrWhiteSpace(text) || text != text.Trim() || text.Length > maxLength)
            throw Protocol(providerLabel, $"returned a missing or invalid {field}.");
        return text;
    }

    // JsonDocument can retain malformed surrogate escapes until a string is
    // decoded. Keep that failure inside the parser, before publishing or buffering
    // it, so the previously accepted prefix remains persistable. Do not catch
    // subscriber failures around ParseChunk: they are not provider violations.
    private static string ReadText(JsonElement value, string providerLabel, string field)
    {
        string? text;
        try { text = value.GetString(); }
        catch (InvalidOperationException)
        {
            throw Protocol(providerLabel, $"returned invalid Unicode in {field}.");
        }
        if (!TextBounds.IsPersistable(text))
            throw Protocol(providerLabel, $"returned unpersistable text in {field}.");
        return text!;
    }

    private static void SetStable(ref string? current, string value, string field, string providerLabel)
    {
        if (current is not null && current != value) throw Protocol(providerLabel, $"changed a streaming {field}.");
        current ??= value;
    }

    private static ProviderProtocolViolationException Protocol(string providerLabel, string detail, Exception? inner = null) =>
        new($"{providerLabel} {detail}", inner);

    private sealed class ParserState
    {
        internal bool HasFrameData;
        internal bool SawDone;
        internal bool SawFinish;
        internal bool SawRole;
        internal string? FinishReason;
        internal ProviderUsage? Usage;
        internal HarnessProviderProgress? LastProgress;
        internal HarnessProviderMetrics? ProviderMetrics;
        internal HarnessProviderMetrics? TensorFoldUsageMetrics;
        internal double? ClientTimeToFirstTokenMilliseconds;
        internal int ContentBytes;
        internal readonly List<ReasoningMarkupNormalizer.Emission> Emissions = [];
    }

    private sealed class ToolCallBuilder
    {
        internal string? Id;
        internal string? Type;
        internal string? Name;
        internal bool StartPublished;
        internal bool Oversized;
        internal int ArgumentBytes;
        internal StringBuilder Arguments { get; } = new();
    }

    private sealed class ProviderProtocolViolationException(string message, Exception? innerException = null)
        : InvalidOperationException(message, innerException);
    private sealed class ProviderReportedErrorSignal(string message) : Exception(message);

    internal sealed record ProviderTurn(
        string? Content,
        string? ReasoningContent,
        IReadOnlyList<ProviderToolCall> ToolCalls,
        HarnessFinishReason FinishReason,
        ProviderUsage? Usage,
        HarnessProviderMetrics? ProviderMetrics = null);
    internal sealed record PartialProviderTurn(string? Content, string? ReasoningContent);
    internal sealed class ProviderStreamProtocolException(
        string message,
        PartialProviderTurn partialTurn,
        Exception innerException) : ProviderProtocolException(
            message,
            innerException),
        IHarnessProviderStreamFailure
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
        IHarnessProviderStreamFailure, IHarnessProviderStreamCancellation
    {
        public PartialProviderTurn PartialTurn { get; } = partialTurn;
        HarnessPartialTurn IHarnessProviderStreamFailure.PartialTurn =>
            new(PartialTurn.Content, PartialTurn.ReasoningContent);
    }
    // The provider ended an accepted stream with its own error event rather than
    // a finish reason. The message carries its bounded diagnostic text.
    internal sealed class ProviderStreamErrorException(
        string message,
        PartialProviderTurn partialTurn) : ProviderUnavailableException(message),
        IHarnessProviderStreamFailure
    {
        public PartialProviderTurn PartialTurn { get; } = partialTurn;
        HarnessPartialTurn IHarnessProviderStreamFailure.PartialTurn =>
            new(PartialTurn.Content, PartialTurn.ReasoningContent);
    }
    internal sealed class ProviderStreamUnavailableException(
        string message,
        PartialProviderTurn partialTurn,
        Exception innerException) : ProviderUnavailableException(message, innerException),
        IHarnessProviderStreamFailure
    {
        public PartialProviderTurn PartialTurn { get; } = partialTurn;
        HarnessPartialTurn IHarnessProviderStreamFailure.PartialTurn =>
            new(PartialTurn.Content, PartialTurn.ReasoningContent);
    }
    internal sealed class ProviderCompletionLimitException : InvalidOperationException,
        IHarnessCompletionLimitFailure
    {
        internal ProviderCompletionLimitException(
            string providerLabel,
            PartialProviderTurn partialTurn,
            ProviderUsage? usage,
            HarnessProviderMetrics? providerMetrics = null,
            IReadOnlyList<ProviderToolCall>? cutToolCalls = null)
            : base($"{providerLabel} exhausted its completion-token budget (finish_reason 'length').")
        {
            PartialTurn = partialTurn;
            Usage = usage;
            ProviderMetrics = providerMetrics;
            CutToolCalls = cutToolCalls ?? [];
        }

        public PartialProviderTurn PartialTurn { get; }
        public ProviderUsage? Usage { get; }
        public HarnessProviderMetrics? ProviderMetrics { get; }
        public IReadOnlyList<ProviderToolCall> CutToolCalls { get; }
        IReadOnlyList<HarnessToolCall> IHarnessCompletionLimitFailure.CutToolCalls =>
            CutToolCalls.Select(call => new HarnessToolCall(call.Id, call.Name, call.ArgumentsJson)
            {
                OversizedArgumentBytes = call.OversizedArgumentBytes,
                CutByOutputLimit = true
            }).ToArray();
        HarnessPartialTurn IHarnessProviderStreamFailure.PartialTurn =>
            new(PartialTurn.Content, PartialTurn.ReasoningContent);
        HarnessTurnUsage? IHarnessCompletionLimitFailure.Usage => Usage is null
            ? null
            : new(
                Usage.PromptTokens,
                Usage.CompletionTokens,
                Usage.CachedPromptTokens,
                Usage.CacheWritePromptTokens);
    }
    internal sealed record ProviderUsage(
        long PromptTokens,
        long CompletionTokens,
        long TotalTokens,
        long? CachedPromptTokens = null,
        long? CacheWritePromptTokens = null);
    // OversizedArgumentBytes is set when the provider sent more than
    // MaxToolArgumentsBytes of arguments; ArgumentsJson is then a placeholder
    // JSON string that records the omission, not the provider's text.
    internal sealed record ProviderToolCall(string Id, string Name, string ArgumentsJson, int? OversizedArgumentBytes = null);

    internal sealed record ProviderToolCallStart(string Id, string Name);
}
