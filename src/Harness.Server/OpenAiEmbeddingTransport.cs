using System.Text.Json;

internal sealed partial class OpenAiEmbeddingTransport(IHttpClientFactory httpClientFactory, TimeProvider? timeProvider = null)
{
    internal const string HttpClientName = "openai.embeddings";

    internal async Task<float[]> EmbedAsync(
        ProviderConfig provider,
        string input,
        int expectedDimensions,
        CancellationToken cancellationToken) =>
        (await SendAsync(
            provider, input, expectedDimensions, 1, cancellationToken))[0];

    internal async Task<IReadOnlyList<float[]>> EmbedBatchAsync(
        ProviderConfig provider,
        IReadOnlyList<string> inputs,
        int expectedDimensions,
        CancellationToken cancellationToken)
    {
        if (inputs.Count is < 1 or > 32 || inputs.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException(
                "Embedding batches require 1 to 32 nonblank inputs.", nameof(inputs));
        return await SendAsync(
            provider, inputs, expectedDimensions, inputs.Count, cancellationToken);
    }

    private async Task<IReadOnlyList<float[]>> SendAsync(
        ProviderConfig provider,
        object input,
        int expectedDimensions,
        int expectedCount,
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
        using var request = OpenAiCompatibleRequestBuilder.JsonPost(
            provider, "v1/embeddings", requestBytes);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
        {
            await using var errorStream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var errorBytes = new byte[16_384];
            var count = 0;
            while (count < errorBytes.Length)
            {
                var read = await errorStream.ReadAsync(errorBytes.AsMemory(count), timeout.Token);
                if (read == 0) break;
                count += read;
            }
            throw EmbeddingProviderFailure.FromBody(response.StatusCode, errorBytes[..count]);
        }
        if (response.Content.Headers.ContentLength > MemoryTools.MaxProviderResponseBytes)
            throw new ProviderProtocolException("Embedding provider response exceeded the 1 MiB limit.");

        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var document = await ReadBoundedJsonAsync(stream, timeout.Token);
        return ParseEmbeddingBatchResponse(
            document.RootElement, expectedDimensions, expectedCount);
    }

    private static async Task<JsonDocument> ReadBoundedJsonAsync(
        Stream stream,
        CancellationToken cancellationToken,
        int maxBytes = MemoryTools.MaxProviderResponseBytes)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[8_192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > maxBytes)
                throw new ProviderProtocolException(
                    "Embedding provider response exceeded its bounded response limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        try
        {
            return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                AllowDuplicateProperties = false,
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

    internal static IReadOnlyList<float[]> ParseEmbeddingBatchResponse(
        JsonElement root,
        int expectedDimensions,
        int expectedCount)
    {
        ProviderResultContract.ValidateEmbeddingDimensions(expectedDimensions);
        if (expectedCount is < 1 or > 32)
            throw new ProviderProtocolException(
                "Embedding provider returned an invalid embedding response.");
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() != expectedCount)
            throw new ProviderProtocolException(
                "Embedding provider returned an invalid embedding response.");
        var results = new float[expectedCount][];
        var seen = new bool[expectedCount];
        var actualDimensions = 0;
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("index", out var index)
                || index.ValueKind != JsonValueKind.Number
                || !index.TryGetInt32(out var indexValue)
                || indexValue < 0 || indexValue >= expectedCount || seen[indexValue]
                || !item.TryGetProperty("embedding", out var embeddingValue)
                || embeddingValue.ValueKind != JsonValueKind.Array)
                throw new ProviderProtocolException(
                    "Embedding provider returned an invalid embedding response.");
            var dimensions = embeddingValue.GetArrayLength();
            ProviderResultContract.ValidateEmbeddingDimensions(dimensions);
            if (actualDimensions != 0 && dimensions != actualDimensions)
                throw new ProviderProtocolException(
                    "Embedding provider returned inconsistent embedding dimensions.");
            actualDimensions = dimensions;
            var embedding = new float[dimensions];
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
            results[indexValue] = ProviderResultContract.ValidateEmbedding(embedding, dimensions);
            seen[indexValue] = true;
        }
        if (seen.Any(value => !value))
            throw new ProviderProtocolException(
                "Embedding provider returned an incomplete embedding response.");
        // A width observation can change durable provider/index configuration.
        // Expose it only after the entire batch is valid with one usable width.
        if (actualDimensions != expectedDimensions)
            throw new EmbeddingDimensionMismatchException(actualDimensions, expectedDimensions);
        return results;
    }
}
