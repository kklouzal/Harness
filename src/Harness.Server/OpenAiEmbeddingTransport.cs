using System.Net.Http.Headers;
using System.Text.Json;

internal sealed class OpenAiEmbeddingTransport(IHttpClientFactory httpClientFactory)
{
    internal const string HttpClientName = "openai.embeddings";

    internal async Task<float[]> EmbedAsync(
        ProviderConfig provider,
        string input,
        int expectedDimensions,
        CancellationToken cancellationToken)
    {
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = provider.Model,
            input
        });
        if (requestBytes.Length > HarnessProviderLimits.MaxProviderRequestBytes)
            throw new InvalidOperationException("Embedding request exceeded the 4 MiB limit.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri(provider.RequireBaseUrl(), "v1/embeddings"))
        {
            Content = new ByteArrayContent(requestBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new ProviderUnavailableException(
                $"Embedding provider returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        if (response.Content.Headers.ContentLength > MemoryTools.MaxProviderResponseBytes)
            throw new ProviderProtocolException("Embedding provider response exceeded the 1 MiB limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var document = await ReadBoundedJsonAsync(stream, timeout.Token);
        return ParseEmbeddingResponse(document.RootElement, expectedDimensions);
    }

    private static async Task<JsonDocument> ReadBoundedJsonAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[8_192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > MemoryTools.MaxProviderResponseBytes)
                throw new ProviderProtocolException(
                    "Embedding provider response exceeded the 1 MiB limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        try
        {
            return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 16
            });
        }
        catch (JsonException exception)
        {
            throw new ProviderProtocolException(
                "Embedding provider returned invalid JSON.", exception);
        }
    }

    internal static float[] ParseEmbeddingResponse(JsonElement root, int expectedDimensions)
    {
        if (!root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() != 1
            || data[0].ValueKind != JsonValueKind.Object
            || !data[0].TryGetProperty("index", out var index)
            || !index.TryGetInt32(out var indexValue)
            || indexValue != 0
            || !data[0].TryGetProperty("embedding", out var embeddingValue)
            || embeddingValue.ValueKind != JsonValueKind.Array)
            throw new ProviderProtocolException(
                "Embedding provider returned an invalid embedding response.");

        var actualDimensions = embeddingValue.GetArrayLength();
        if (actualDimensions != expectedDimensions)
            throw new ProviderProtocolException(
                $"Embedding provider returned an embedding with {actualDimensions} dimensions; expected {expectedDimensions}.");

        var embedding = new float[expectedDimensions];
        var offset = 0;
        foreach (var value in embeddingValue.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.Number
                || !value.TryGetSingle(out var component)
                || !float.IsFinite(component))
                throw new ProviderProtocolException(
                    "Embedding provider returned an invalid embedding component.");
            embedding[offset++] = component;
        }
        return embedding;
    }
}
