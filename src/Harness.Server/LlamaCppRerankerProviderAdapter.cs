using System.Text.Json;

/// <summary>
/// A llama.cpp server started with <c>--reranking</c> (docs/providers.md#reranking): a cross-encoder behind
/// <c>POST /v1/rerank</c>. Its model catalog is the server's <c>/v1/models</c> and its health the server's
/// <c>/health</c>, as for the llama.cpp chat type; it serves no other purpose.
/// </summary>
internal sealed class LlamaCppRerankerProviderAdapter(
    LlamaCppRerankTransport transport,
    OpenAiCompatibleContextService contextService,
    ProviderStatusProbe statusProbe) : IProviderPlugin, IProviderRerankingCapability,
    IProviderModelCatalogCapability, IProviderHealthCapability
{
    internal static readonly ProviderPluginDescriptor PluginDescriptor = new(
        ProviderTypes.LlamaCppReranker, "llama.cpp reranker",
        ProviderCapabilities.Reranking | ProviderCapabilities.ModelCatalog | ProviderCapabilities.Health,
        [
            new("baseUrl", "Base URL", ProviderConfigurationFieldType.HttpUrl, Required: true,
                HelpText: "The llama.cpp server started with --reranking, without /v1, for example http://192.168.1.250:18082/.",
                MaximumLength: ProviderConfig.MaxBaseUrlLength, Projection: ProviderConfigurationProjection.BaseUrl)
        ]);

    public ProviderPluginDescriptor Descriptor => PluginDescriptor;

    public Task<IReadOnlyList<double>> RerankAsync(ProviderConfig provider, string query, IReadOnlyList<string> documents,
        CancellationToken cancellationToken) =>
        OpenAiCompatibleFailureBoundary.InvokeAsync(
            () => transport.RerankAsync(provider, query, documents, cancellationToken),
            "Reranking provider is unavailable.", cancellationToken);

    public Task<IReadOnlyList<ProviderModel>> ListModelsAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        OpenAiCompatibleFailureBoundary.InvokeAsync(
            async () => (IReadOnlyList<ProviderModel>)(await contextService.ListModelsAsync(
                    provider, cancellationToken, PluginDescriptor.DisplayName))
                .Select(model => new ProviderModel(model.Id, model.ContextMaximum)).ToArray(),
            "Reranking provider model catalog is unavailable.", cancellationToken);

    public async Task<ProviderHealthStatus> GetHealthAsync(ProviderConfig provider, CancellationToken cancellationToken) =>
        new(await statusProbe.GetStatusAsync(provider, cancellationToken));
}

/// <summary>
/// llama.cpp's rerank endpoint (server README, "POST /reranking"; <c>format_response_rerank</c>): the request names the
/// model, the query, the documents and <c>top_n</c>; the response's <c>results</c> are <c>{index, relevance_score}</c>
/// sorted by descending score and cut to <c>top_n</c>. Harness asks for every document and maps each score back by its
/// index, so the result is in input order; a missing, repeated or out-of-range index, a non-finite score or an
/// oversized response is a protocol failure. The provider's request timeout covers the call.
/// </summary>
internal sealed class LlamaCppRerankTransport(IHttpClientFactory httpClientFactory)
{
    internal const string HttpClientName = "llama.cpp.rerank";
    internal const string RelativePath = "v1/rerank";
    internal const int MaxDocuments = 128;
    // 128 results of {"index":127,"relevance_score":-1.2345678901234567e-300} and the envelope fit many times over.
    internal const int MaxResponseBytes = 64 * 1024;

    internal async Task<IReadOnlyList<double>> RerankAsync(ProviderConfig provider, string query,
        IReadOnlyList<string> documents, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(query) || !TextBounds.IsPersistable(query))
            throw new ArgumentException("A rerank query must be nonblank, valid text.", nameof(query));
        ArgumentNullException.ThrowIfNull(documents);
        if (documents.Count is < 1 or > MaxDocuments
            || documents.Any(document => string.IsNullOrWhiteSpace(document) || !TextBounds.IsPersistable(document)))
            throw new ArgumentException($"Reranking takes 1 to {MaxDocuments} nonblank, valid documents.", nameof(documents));
        var requestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            model = provider.Model,
            query,
            documents,
            top_n = documents.Count
        });
        if (requestBytes.Length > HarnessProviderLimits.MaxProviderRequestBytes)
            throw new ArgumentException("A rerank request exceeded the 4 MiB limit.", nameof(documents));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(provider.RequestTimeout);
        using var request = OpenAiCompatibleRequestBuilder.JsonPost(provider, RelativePath, requestBytes);
        using var client = httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (!response.IsSuccessStatusCode)
            throw new ProviderUnavailableException(
                $"Reranking provider returned HTTP {(int)response.StatusCode} ({response.StatusCode}).");
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new ProviderProtocolException("Reranking provider response exceeded the 64 KiB limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var document = await ReadBoundedJsonAsync(stream, timeout.Token);
        return ParseScores(document.RootElement, documents.Count);
    }

    private static async Task<JsonDocument> ReadBoundedJsonAsync(Stream stream, CancellationToken cancellationToken)
    {
        await using var buffer = new MemoryStream();
        var chunk = new byte[8 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) break;
            if (buffer.Length + read > MaxResponseBytes)
                throw new ProviderProtocolException("Reranking provider response exceeded the 64 KiB limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        try
        {
            return JsonDocument.Parse(buffer.ToArray(), new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                AllowDuplicateProperties = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 8
            });
        }
        catch (JsonException exception)
        {
            throw new ProviderProtocolException("Reranking provider returned invalid JSON.", exception);
        }
    }

    /// <summary>One score per document in input order, from results that must name every index exactly once.</summary>
    internal static IReadOnlyList<double> ParseScores(JsonElement root, int documentCount)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("results", out var results)
            || results.ValueKind != JsonValueKind.Array
            || results.GetArrayLength() != documentCount)
            throw new ProviderProtocolException("Reranking provider returned an invalid result list.");
        var scores = new double[documentCount];
        var seen = new bool[documentCount];
        foreach (var item in results.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("index", out var index)
                || index.ValueKind != JsonValueKind.Number
                || !index.TryGetInt32(out var position)
                || position < 0 || position >= documentCount || seen[position]
                || !item.TryGetProperty("relevance_score", out var score)
                || score.ValueKind != JsonValueKind.Number
                || !score.TryGetDouble(out var value)
                || !double.IsFinite(value))
                throw new ProviderProtocolException("Reranking provider returned an invalid result.");
            scores[position] = value;
            seen[position] = true;
        }
        return Array.AsReadOnly(scores);
    }
}
