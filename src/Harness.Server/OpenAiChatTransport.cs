using System.Net.Http.Headers;

internal sealed class OpenAiChatTransport(IHttpClientFactory httpClientFactory)
{
    internal const string HttpClientName = "openai.chat";

    internal async Task<OpenAiChatStreamParser.ProviderTurn> CompleteStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        string toolChoice,
        Func<string, ValueTask> onContentDelta,
        Func<string, ValueTask> onReasoningDelta,
        CancellationToken cancellationToken,
        Action<int> onResponseBytes)
    {
        var maxStreamBytes = RunWorker.CalculateProviderStreamByteLimit(maxCompletionTokens);
        var requestBytes = LlamaCppRequestBuilder.SerializeChatRequest(
            provider.Model,
            messages,
            stream: true,
            maxCompletionTokens,
            toolChoice);

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(provider.BaseUrl, "v1/chat/completions"))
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
            throw new InvalidOperationException(
                $"llama.cpp returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("llama.cpp returned a non-SSE streaming response.");
        }
        if (response.Content.Headers.ContentLength > maxStreamBytes)
        {
            throw new InvalidOperationException(
                $"llama.cpp response exceeded the {maxStreamBytes}-byte stream limit.");
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await OpenAiChatStreamParser.ParseAsync(
            responseStream,
            (delta, _) => onContentDelta(delta),
            (delta, _) => onReasoningDelta(delta),
            cancellationToken,
            onResponseBytes,
            maxStreamBytes);
    }
}
