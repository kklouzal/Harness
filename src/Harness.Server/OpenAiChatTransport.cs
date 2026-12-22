using System.Text.Json;

internal sealed class OpenAiChatTransport(IHttpClientFactory httpClientFactory,
    ThinkingControlDiscovery? thinkingDiscovery = null, TimeProvider? timeProvider = null)
{
    private readonly ThinkingControlDiscovery thinkingDiscovery = thinkingDiscovery ?? new(httpClientFactory);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    internal const string HttpClientName = "openai.chat";

    internal async Task<HarnessTurnResult> CompleteStreamingWithToolsAsync(
        ProviderConfig provider,
        string providerLabel,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        string toolChoice,
        IReadOnlyList<HarnessToolDefinition> tools,
        Func<string, ValueTask> onContentDelta,
        Func<string, ValueTask> onReasoningDelta,
        Func<HarnessToolCallStart, ValueTask> onToolCallStarted,
        Action<int> onResponseBytes,
        CancellationToken cancellationToken,
        OpenAiChatTelemetryDialect telemetryDialect = OpenAiChatTelemetryDialect.Standard,
        Func<HarnessProviderProgress, ValueTask>? onProviderProgress = null,
        OpenAiCompatibleRequestOptions requestOptions = default,
        int? thinkingTokenBudget = null,
        string thinkingTokenBudgetFieldName = "thinking_token_budget",
        string? reasoningEffort = null,
        bool continueFinalMessage = false)
    {
        var profile = await thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken);
        var control = reasoningEffort is null ? ThinkingControl.Unknown : profile.Select(reasoningEffort);
        var maxStreamBytes = RunWorker.CalculateProviderStreamByteLimit(maxCompletionTokens);
        // A TensorFold background stream can yield its lane and replay from its
        // prompt, so its progress could repeat after output; only foreground
        // TensorFold streams request llama.cpp-shaped prompt progress.
        var includePromptProgress = telemetryDialect == OpenAiChatTelemetryDialect.LlamaCpp
            || telemetryDialect == OpenAiChatTelemetryDialect.TensorFold && !requestOptions.BackgroundPriority;
        var requestBytes = OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            provider.Model,
            messages,
            stream: true,
            maxCompletionTokens,
            toolChoice,
            tools,
            mediaBudget: MediaLimits.Resolve(provider.ConfigurationJson, null).EncodedBudget,
            includePromptProgress: includePromptProgress,
            requestOptions: requestOptions,
            thinkingControl: control,
            thinkingTokenBudget: thinkingTokenBudget,
            thinkingTokenBudgetFieldName: thinkingTokenBudgetFieldName,
            thinkingProfile: profile, providerType: provider.Type,
            continueFinalMessage: continueFinalMessage);

        using var request = OpenAiCompatibleRequestBuilder.JsonPost(
            provider, "v1/chat/completions", requestBytes);

        var client = httpClientFactory.CreateClient(HttpClientName);
        // Discovery, rendering and payload preparation are excluded. The client
        // observation includes HTTP/queue/stream latency, not only GPU work.
        var observeFirstOutput = telemetryDialect == OpenAiChatTelemetryDialect.TensorFold;
        var requestStarted = observeFirstOutput ? clock.GetTimestamp() : 0;
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        onResponseBytes(0);

        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderHttpStatusException(
                $"{providerLabel} returned HTTP {(int)response.StatusCode} ({response.StatusCode}).",
                (int)response.StatusCode, RetryAfter(response));
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderProtocolException($"{providerLabel} returned a non-SSE streaming response.");
        }
        if (response.Content.Headers.ContentLength > maxStreamBytes)
        {
            throw new ProviderProtocolException(
                $"{providerLabel} response exceeded the {maxStreamBytes}-byte stream limit.");
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var turn = await OpenAiChatStreamParser.ParseAsync(
            responseStream,
            (delta, _) => onContentDelta(delta),
            (delta, _) => onReasoningDelta(delta),
            cancellationToken,
            onResponseBytes,
            maxStreamBytes,
            providerLabel,
            (call, _) => onToolCallStarted(
                new HarnessToolCallStart(call.Id, call.Name)),
            onProviderProgress is null
                ? null
                : (progress, _) => onProviderProgress(progress),
            telemetryDialect,
            onFirstOutput: observeFirstOutput
                ? () => clock.GetElapsedTime(requestStarted).TotalMilliseconds
                : null);
        var usage = turn.Usage is null
            ? new HarnessTurnUsage(null, null, null)
            : new HarnessTurnUsage(
                turn.Usage.PromptTokens,
                turn.Usage.CompletionTokens,
                turn.Usage.CachedPromptTokens,
                turn.Usage.CacheWritePromptTokens);
        return new HarnessTurnResult(
            null,
            null,
            turn.Content,
            turn.ReasoningContent,
            turn.ToolCalls.Select(call =>
                new HarnessToolCall(call.Id, call.Name, call.ArgumentsJson)
                {
                    OversizedArgumentBytes = call.OversizedArgumentBytes
                }).ToArray(),
            usage,
            turn.FinishReason,
            ProviderMetrics: turn.ProviderMetrics);
    }

    // RFC 9110 Retry-After: delay-seconds or an HTTP-date. A date already past
    // means "now"; an absent or unparsable header is no hint.
    private TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        if (response.Headers.RetryAfter is not { } retryAfter) return null;
        if (retryAfter.Delta is { } delta) return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (retryAfter.Date is not { } date) return null;
        var remaining = date - clock.GetUtcNow();
        return remaining < TimeSpan.Zero ? TimeSpan.Zero : remaining;
    }

    internal async Task<HarnessTextCompletion> CompleteNonStreamingAsync(
        ProviderConfig provider,
        string providerLabel,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        CancellationToken cancellationToken,
        OpenAiCompatibleRequestOptions requestOptions = default,
        bool? enableThinking = null,
        HarnessJsonSchema? jsonSchema = null,
        HarnessFunctionDefinition? function = null,
        HarnessFunctionDefinition? additionalFunction = null,
        int? thinkingTokenBudget = null,
        string thinkingTokenBudgetFieldName = "thinking_token_budget",
        OpenAiChatTelemetryDialect telemetryDialect = OpenAiChatTelemetryDialect.Standard)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);
        var profile = await thinkingDiscovery.ResolveProfileAsync(provider, cancellationToken);
        var control = enableThinking is null ? ThinkingControl.Unknown : profile.Toggle.ForRequest(enableThinking);
        var requestBytes = OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            provider.Model, messages, maxCompletionTokens, temperature, requestOptions,
            enableThinking, jsonSchema, function,
            control,
            additionalFunction,
            thinkingTokenBudget,
            thinkingTokenBudgetFieldName, profile, provider.Type);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var request = OpenAiCompatibleRequestBuilder.JsonPost(
            provider, "v1/chat/completions", requestBytes);

        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (response.StatusCode is System.Net.HttpStatusCode.TooManyRequests
            or System.Net.HttpStatusCode.ServiceUnavailable)
            throw new ProviderTransientCompletionException((int)response.StatusCode);
        if (!response.IsSuccessStatusCode)
            throw new ProviderUnavailableException(
                $"{providerLabel} returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json",
                StringComparison.OrdinalIgnoreCase))
            throw new ProviderProtocolException(
                $"{providerLabel} returned a non-JSON completion response.");
        if (response.Content.Headers.ContentLength is long length && length > maxResponseBytes)
            throw new ProviderProtocolException(
                $"{providerLabel} response exceeded the {maxResponseBytes}-byte limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var bounded = new BoundedReadStream(
            stream,
            maxResponseBytes,
            () => new ProviderProtocolException(
                $"{providerLabel} response exceeded the {maxResponseBytes}-byte limit."));
        try
        {
            using var document = await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            }, timeout.Token);
            return OpenAiNonStreamingCompletionParser.Parse(
                document.RootElement, providerLabel, function, additionalFunction,
                normalizeMarkup: jsonSchema is null && provider.Type != ProviderTypes.TensorFold,
                telemetryDialect: telemetryDialect);
        }
        catch (JsonException exception)
        {
            throw new ProviderProtocolException(
                $"{providerLabel} returned invalid completion JSON.", exception);
        }
    }


}

internal static class OpenAiNonStreamingCompletionParser
{
    // normalizeMarkup: plain-text replies get the same leaked-markup normalization
    // as streamed turns (content only; this result has no reasoning). JSON-schema
    // replies are data, and TensorFold returns clean text, so neither is rewritten.
    internal static HarnessTextCompletion Parse(
        JsonElement root, string providerLabel, HarnessFunctionDefinition? function = null,
        HarnessFunctionDefinition? additionalFunction = null, bool normalizeMarkup = false,
        OpenAiChatTelemetryDialect telemetryDialect = OpenAiChatTelemetryDialect.Standard)
    {
        HarnessTextUsage? usage = null;
        HarnessProviderMetrics? metrics = null;
        try
        {
            if (root.ValueKind != JsonValueKind.Object) throw Invalid(providerLabel);
            usage = ReadUsage(root, providerLabel);
            if (usage is not null)
            {
                (var cached, var written, metrics) = OpenAiChatStreamParser.ReadCompletionTelemetry(root, telemetryDialect, providerLabel);
                usage = usage with { CachedPromptTokens = cached, CacheWritePromptTokens = written };
            }
            if (!TryGetUnique(root, "choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() != 1
                || choices[0].ValueKind != JsonValueKind.Object)
                throw Invalid(providerLabel);

            var choice = choices[0];
            if (!TryGetUnique(choice, "index", out var index)
                || index.ValueKind != JsonValueKind.Number
                || !index.TryGetInt32(out var choiceIndex) || choiceIndex != 0
                || !TryGetUnique(choice, "finish_reason", out var finishReason)
                || finishReason.ValueKind != JsonValueKind.String
                || !TryGetUnique(choice, "message", out var message)
                || message.ValueKind != JsonValueKind.Object
                || !TryGetUnique(message, "role", out var role)
                || role.ValueKind != JsonValueKind.String || role.GetString() != "assistant")
                throw Invalid(providerLabel);

            var normalizedFinishReason = finishReason.GetString() switch
            {
                "stop" => HarnessFinishReason.Completed,
                "tool_calls" when function is not null => HarnessFinishReason.Completed,
                "length" => HarnessFinishReason.OutputLimit,
                _ => throw Invalid(providerLabel)
            };
            if (function is not null)
            {
                var call = ReadFunctionCall(message, function.Name, additionalFunction?.Name,
                    normalizedFinishReason, providerLabel, usage);
                return new(call?.ArgumentsJson ?? "", normalizedFinishReason, usage, call, metrics);
            }

            if (!TryGetUnique(message, "content", out var content))
                throw new ProviderTextCompletionException("missing_or_duplicate_content", normalizedFinishReason, usage);
            if (content.ValueKind != JsonValueKind.String)
                throw new ProviderTextCompletionException(content.ValueKind == JsonValueKind.Null
                    ? "null_content" : "invalid_content_type", normalizedFinishReason, usage);
            if (HasInvalidOrNonemptyToolCalls(message))
                throw new ProviderTextCompletionException("unexpected_tool_calls", normalizedFinishReason, usage);
            var text = content.GetString()!;
            if (normalizeMarkup)
                text = ReasoningMarkupNormalizer.Normalize(text, HasReasoning(message)).Content;
            return new(text, normalizedFinishReason, usage, ProviderMetrics: metrics);
        }
        catch (InvalidOperationException exception) when (exception is not ProviderProtocolException)
        {
            // JsonDocument can retain malformed surrogate escapes until a property
            // name or string is decoded. Keep these provider bytes inside the boundary.
            if (function is not null)
                throw new ProviderFunctionSubmissionException(providerLabel, "invalid_call", usage);
            throw Invalid(providerLabel);
        }
        catch (ProviderProtocolException exception) when (
            function is not null && exception is not ProviderFunctionSubmissionException)
        {
            throw new ProviderFunctionSubmissionException(providerLabel, "invalid_call", usage);
        }
    }

    private static HarnessToolCall? ReadFunctionCall(JsonElement message, string expectedName,
        string? additionalName, HarnessFinishReason finishReason, string providerLabel, HarnessTextUsage? usage)
    {
        ProviderFunctionSubmissionException Failure(string category) =>
            new(providerLabel, category, usage, finishReason, ReadReplayableCalls(message));
        // Ordinary assistant prose is not a submission; null/absent content is normal for tool calls.
        if (CountProperties(message, "content") > 1
            || TryGetUnique(message, "content", out var content)
                && content.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
            throw Failure("invalid_call");
        if (CountProperties(message, "tool_calls") > 1) throw Failure("invalid_call");
        if (!TryGetUnique(message, "tool_calls", out var calls) || calls.ValueKind == JsonValueKind.Null
            || calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() == 0)
        {
            // An exhausted response may end before the call starts. Preserve its finish/usage
            // so callers hold it as output exhaustion instead of losing billed tokens.
            if (finishReason == HarnessFinishReason.OutputLimit) return null;
            throw Failure("missing_call");
        }
        if (calls.ValueKind != JsonValueKind.Array) throw Failure("invalid_call");
        if (calls.GetArrayLength() != 1) throw Failure("multiple_calls");
        var call = calls[0];
        if (call.ValueKind != JsonValueKind.Object
            || !TryGetUnique(call, "id", out var id) || id.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(id.GetString())
            || !TryGetUnique(call, "type", out var type) || type.ValueKind != JsonValueKind.String
            || type.GetString() != "function"
            || !TryGetUnique(call, "function", out var definition) || definition.ValueKind != JsonValueKind.Object
            || !TryGetUnique(definition, "name", out var name) || name.ValueKind != JsonValueKind.String)
            throw Failure("invalid_call");
        if (name.GetString() != expectedName && (additionalName is null || name.GetString() != additionalName))
            throw Failure("unexpected_call");
        if (!TryGetUnique(definition, "arguments", out var arguments)
            || arguments.ValueKind != JsonValueKind.String)
            throw Failure("invalid_call");
        // Domain validators parse the argument schema. Partial JSON on length finishes
        // must reach their existing output-limit handling without being executed.
        var result = new HarnessToolCall(id.GetString()!, name.GetString()!, arguments.GetString()!);
        if (!TextBounds.IsPersistable(result.CallId) || result.CallId.Length > HarnessProviderLimits.MaxToolCallIdLength
            || !TextBounds.IsPersistable(result.ArgumentsJson))
            throw Failure("invalid_call");
        return result;
    }

    // Capture only a complete, bounded group. Ambiguous properties or absent call
    // identities cannot be repaired by inventing a call or dropping its siblings.
    private static IReadOnlyList<HarnessToolCall> ReadReplayableCalls(JsonElement message)
    {
        if (!TryGetUnique(message, "tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array
            || calls.GetArrayLength() is 0 or > PrivateToolFeedback.MaximumCalls) return [];
        var received = new List<HarnessToolCall>(calls.GetArrayLength());
        var characters = 0L;
        foreach (var call in calls.EnumerateArray())
        {
            if (call.ValueKind != JsonValueKind.Object
                || !TryGetUnique(call, "id", out var id) || id.ValueKind != JsonValueKind.String
                || !TryGetUnique(call, "type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "function"
                || !TryGetUnique(call, "function", out var function) || function.ValueKind != JsonValueKind.Object
                || !TryGetUnique(function, "name", out var name) || name.ValueKind != JsonValueKind.String
                || !TryGetUnique(function, "arguments", out var arguments) || arguments.ValueKind != JsonValueKind.String) return [];
            var item = new HarnessToolCall(id.GetString()!, name.GetString()!, arguments.GetString()!);
            if (!PrivateToolFeedback.HasValidIdentity(item) || !TextBounds.IsPersistable(item.ArgumentsJson)) return [];
            characters += item.CallId.Length + item.Name.Length + item.ArgumentsJson.Length;
            if (characters > HarnessProviderLimits.MaxProviderResponseBytes) return [];
            received.Add(item);
        }
        return received;
    }

    private static HarnessTextUsage? ReadUsage(JsonElement root, string providerLabel)
    {
        if (!TryGetUnique(root, "usage", out var usage))
        {
            if (CountProperties(root, "usage") > 1) throw Invalid(providerLabel);
            return null;
        }
        if (usage.ValueKind != JsonValueKind.Object
            || !TryReadNonnegativeInt(usage, "prompt_tokens", out var promptTokens)
            || !TryReadNonnegativeInt(usage, "completion_tokens", out var completionTokens)
            || !TryReadNonnegativeInt(usage, "total_tokens", out var totalTokens)
            || (long)promptTokens + completionTokens != totalTokens)
            throw Invalid(providerLabel);
        return new(promptTokens, completionTokens, totalTokens);
    }

    // Reasoning the provider separated (llama.cpp/TensorFold reasoning_content,
    // vLLM reasoning). It only gates the "</think>" recovery and is not returned or
    // decoded: a nonempty JSON string has more raw text than its two quotes.
    private static bool HasReasoning(JsonElement message) =>
        message.EnumerateObject().Any(property => property.Name is "reasoning_content" or "reasoning"
            && property.Value.ValueKind == JsonValueKind.String && property.Value.GetRawText().Length > 2);

    private static bool HasInvalidOrNonemptyToolCalls(JsonElement message)
    {
        var count = CountProperties(message, "tool_calls");
        if (count == 0) return false;
        if (count != 1 || !TryGetUnique(message, "tool_calls", out var toolCalls)) return true;
        return toolCalls.ValueKind switch
        {
            JsonValueKind.Null => false,
            JsonValueKind.Array => toolCalls.GetArrayLength() != 0,
            _ => true
        };
    }

    private static bool TryReadNonnegativeInt(JsonElement parent, string name, out int value)
    {
        value = 0;
        return TryGetUnique(parent, name, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out value)
            && value >= 0;
    }

    private static bool TryGetUnique(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (property.Name != name) continue;
            if (found) return false;
            found = true;
            value = property.Value;
        }
        return found;
    }

    private static int CountProperties(JsonElement element, string name) =>
        element.EnumerateObject().Count(property => property.Name == name);

    private static ProviderProtocolException Invalid(string providerLabel) =>
        new($"{providerLabel} returned an invalid completion envelope.");
}

// Fixed categories and validated usage only: never retain provider content or reasoning.
internal sealed class ProviderTextCompletionException(
    string category, HarnessFinishReason finishReason, HarnessTextUsage? usage)
    : ProviderProtocolException($"Provider completion rejected: {category}; finish={finishReason}; prompt_tokens={usage?.PromptTokens}; completion_tokens={usage?.CompletionTokens}.")
{
    internal string Diagnostic => Message;
    internal HarnessTextUsage? Usage { get; } = usage;
}

internal sealed class ProviderTransientCompletionException(int statusCode)
    : ProviderUnavailableException($"Provider temporarily rejected completion (HTTP {statusCode}).")
{
    internal int StatusCode { get; } = statusCode;
}
