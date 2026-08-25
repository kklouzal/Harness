using System.Net.Http.Headers;
using System.Text.Json;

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
            new Uri(provider.RequireHttpBaseUrl(), "v1/chat/completions"))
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
                $"{ProviderLabel(provider)} returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{ProviderLabel(provider)} returned a non-SSE streaming response.");
        }
        if (response.Content.Headers.ContentLength > maxStreamBytes)
        {
            throw new InvalidOperationException(
                $"{ProviderLabel(provider)} response exceeded the {maxStreamBytes}-byte stream limit.");
        }

        await using var responseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await OpenAiChatStreamParser.ParseAsync(
            responseStream,
            (delta, _) => onContentDelta(delta),
            (delta, _) => onReasoningDelta(delta),
            cancellationToken,
            onResponseBytes,
            maxStreamBytes,
            ProviderLabel(provider));
    }

    internal async Task<JsonDocument> CompleteNonStreamingAsync(
        ProviderConfig provider,
        IReadOnlyList<object> messages,
        int maxCompletionTokens,
        double? temperature,
        int maxResponseBytes,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxResponseBytes);
        var requestBytes = LlamaCppRequestBuilder.SerializePlainChatRequest(
            provider.Model, messages, maxCompletionTokens, temperature);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var request = new HttpRequestMessage(
            HttpMethod.Post, new Uri(provider.RequireHttpBaseUrl(), "v1/chat/completions"))
        {
            Content = new ByteArrayContent(requestBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"{ProviderLabel(provider)} returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{ProviderLabel(provider)} returned a non-JSON completion response.");
        if (response.Content.Headers.ContentLength is long length && length > maxResponseBytes)
            throw new InvalidOperationException(
                $"{ProviderLabel(provider)} response exceeded the {maxResponseBytes}-byte limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var bounded = new BoundedReadStream(stream, maxResponseBytes, ProviderLabel(provider));
        try
        {
            return await JsonDocument.ParseAsync(bounded, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 32
            }, timeout.Token);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                $"{ProviderLabel(provider)} returned invalid completion JSON.", exception);
        }
    }

    private static string ProviderLabel(ProviderConfig provider) =>
        provider.Type == ProviderTypes.Vllm ? "vLLM" : "llama.cpp";

    private sealed class BoundedReadStream(Stream inner, int maxBytes, string providerLabel) : Stream
    {
        private int _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var allowed = Math.Min(buffer.Length, maxBytes + 1 - _read);
            if (allowed <= 0) throw TooLarge();
            var read = await inner.ReadAsync(buffer[..allowed], cancellationToken);
            _read += read;
            if (_read > maxBytes) throw TooLarge();
            return read;
        }
        private InvalidOperationException TooLarge() => new(
            $"{providerLabel} response exceeded the {maxBytes}-byte limit.");
        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync();
            GC.SuppressFinalize(this);
        }
    }
}
