/// <summary>
/// A cross-encoder reranker (docs/providers.md#reranking): reads the query and each document together and returns one
/// relevance score per document, in input order. Active memory's relevance gate uses it (docs/memory.md#active-memory).
/// </summary>
internal interface IProviderRerankingCapability
{
    /// <summary>One finite score per document, aligned with <paramref name="documents"/>.</summary>
    Task<IReadOnlyList<double>> RerankAsync(ProviderConfig provider, string query, IReadOnlyList<string> documents,
        CancellationToken cancellationToken);
}
