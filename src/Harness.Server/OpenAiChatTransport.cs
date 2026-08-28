using System.Net.Http.Headers;
using System.Text.Json;

internal sealed class OpenAiChatTransport(IHttpClientFactory httpClientFactory)
{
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
        OpenAiCompatibleCacheOptions cacheOptions = default)
    {
        var maxStreamBytes = RunWorker.CalculateProviderStreamByteLimit(maxCompletionTokens);
        var requestBytes = OpenAiCompatibleRequestBuilder.SerializeChatRequest(
            provider.Model,
            messages,
            stream: true,
            maxCompletionTokens,
            toolChoice,
            tools,
            includePromptProgress: telemetryDialect == OpenAiChatTelemetryDialect.LlamaCpp,
            cacheOptions: cacheOptions);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(provider.RequireBaseUrl(), "v1/chat/completions"))
        {
            Content = new ByteArrayContent(requestBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        onResponseBytes(0);

        if (!response.IsSuccessStatusCode)
        {
            throw new ProviderUnavailableException(
                $"{providerLabel} returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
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
            telemetryDialect);
        var cachedPromptTokens = turn.Usage?.CachedPromptTokens
            ?? (telemetryDialect == OpenAiChatTelemetryDialect.LlamaCpp
                ? turn.ProviderMetrics?.CachedInputTokens
                : null);
        var usage = turn.Usage is null
            ? new HarnessTurnUsage(null, null, null)
            : new HarnessTurnUsage(
                turn.Usage.PromptTokens,
                turn.Usage.CompletionTokens,
                cachedPromptTokens,
                turn.Usage.CacheWritePromptTokens);
        return new HarnessTurnResult(
            null,
            null,
            turn.Content,
            turn.ReasoningContent,
            turn.ToolCalls.Select(call =>
                new HarnessToolCall(call.Id, call.Name, call.ArgumentsJson)).ToArray(),
            usage,
            turn.FinishReason,
            ProviderMetrics: turn.ProviderMetrics);
    }

    internal async Task<HarnessTextCompletion> CompleteNonStreamingAsync(
        ProviderConfig provider,
        string providerLabel,
        IReadOnlyList<HarnessMessage> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        CancellationToken cancellationToken,
        OpenAiCompatibleCacheOptions cacheOptions = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);
        var requestBytes = OpenAiCompatibleRequestBuilder.SerializePlainChatRequest(
            provider.Model, messages, maxCompletionTokens, temperature, cacheOptions);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var request = new HttpRequestMessage(
            HttpMethod.Post, new Uri(provider.RequireBaseUrl(), "v1/chat/completions"))
        {
            Content = new ByteArrayContent(requestBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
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
                document.RootElement, providerLabel);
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
    internal static HarnessTextCompletion Parse(JsonElement root, string providerLabel)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !TryGetUnique(root, "choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() != 1
            || choices[0].ValueKind != JsonValueKind.Object)
            throw Invalid(providerLabel);

        var choice = choices[0];
        if (!TryGetUnique(choice, "index", out var index)
            || !index.TryGetInt32(out var choiceIndex)
            || choiceIndex != 0
            || !TryGetUnique(choice, "finish_reason", out var finishReason)
            || finishReason.ValueKind != JsonValueKind.String
            || !TryGetUnique(choice, "message", out var message)
            || message.ValueKind != JsonValueKind.Object
            || !TryGetUnique(message, "role", out var role)
            || role.ValueKind != JsonValueKind.String
            || role.GetString() != "assistant"
            || !TryGetUnique(message, "content", out var content)
            || content.ValueKind != JsonValueKind.String
            || HasInvalidOrNonemptyToolCalls(message))
            throw Invalid(providerLabel);

        HarnessTextUsage? usage = null;
        if (TryGetUnique(root, "usage", out var usageElement))
        {
            if (usageElement.ValueKind != JsonValueKind.Object)
                throw Invalid(providerLabel);
            if (CountProperties(usageElement, "prompt_tokens") > 1
                || CountProperties(usageElement, "completion_tokens") > 1
                || CountProperties(usageElement, "total_tokens") > 1)
                throw Invalid(providerLabel);
            if (!TryReadNonnegativeInt(usageElement, "prompt_tokens", out var promptTokens)
                || !TryReadNonnegativeInt(usageElement, "completion_tokens", out var completionTokens)
                || !TryReadNonnegativeInt(usageElement, "total_tokens", out var totalTokens)
                || (long)promptTokens + completionTokens != totalTokens)
                throw Invalid(providerLabel);
            usage = new(promptTokens, completionTokens, totalTokens);
        }
        else if (CountProperties(root, "usage") > 1)
        {
            throw Invalid(providerLabel);
        }

        var normalizedFinishReason = finishReason.GetString() switch
        {
            "stop" => HarnessFinishReason.Completed,
            "length" => HarnessFinishReason.OutputLimit,
            _ => throw Invalid(providerLabel)
        };
        return new(content.GetString()!, normalizedFinishReason, usage);
    }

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
