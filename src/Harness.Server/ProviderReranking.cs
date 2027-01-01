/// <summary>
/// A cross-encoder reranker (docs/providers.md#reranking): reads the query and each document together and returns one
/// relevance score per document, in input order. Every feature asks it through <see cref="OptionalReranking"/>.
/// </summary>
internal interface IProviderRerankingCapability
{
    /// <summary>One finite score per document, aligned with <paramref name="documents"/>.</summary>
    Task<IReadOnlyList<double>> RerankAsync(ProviderConfig provider, string query, IReadOnlyList<string> documents,
        CancellationToken cancellationToken);
}

/// <summary>
/// Reranking as a step that work can go without: nothing that goes wrong here fails the work, it has no scores then and
/// keeps its own order. Scores are for comparing the documents of one request; only active memory holds them against fixed
/// numbers, which are fitted to its models. Logs carry numbers, never text.
/// </summary>
internal sealed class OptionalReranking(IProviderRegistryReader registry, ProviderAdapterCatalog adapters, ProviderOutageTracker? outages)
{
    internal sealed record Reranker(ProviderConfig Provider, IProviderRerankingCapability Capability);

    /// <summary>The enabled reranking default, also while it is down; null without one.</summary>
    internal async Task<Reranker?> ConfiguredAsync(Guid owner, CancellationToken cancellationToken) =>
        await registry.GetDefaultRerankingAsync(owner, cancellationToken) is { Enabled: true } provider
            && adapters.TryResolveCapability<IProviderRerankingCapability>(provider.Type, out var capability) ? new(provider, capability!) : null;

    /// <summary>The reranking default when it can be asked now: null without one and during its outage.</summary>
    internal async Task<Reranker?> FindAsync(Guid owner, CancellationToken cancellationToken) =>
        await ConfiguredAsync(owner, cancellationToken) is { } reranker && outages?.Get(reranker.Provider.Id) is null ? reranker : null;

    /// <summary>
    /// One request: a score per document in input order, or null when there is none within <paramref name="limit"/> (or the
    /// provider's request timeout, if shorter) or anything else fails. Only <paramref name="cancellationToken"/> is passed on.
    /// </summary>
    internal static async Task<IReadOnlyList<double>?> ScoreAsync(Reranker reranker, string work, string query, IReadOnlyList<string> documents,
        TimeSpan limit, ILogger? logger, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit > reranker.Provider.RequestTimeout) limit = reranker.Provider.RequestTimeout;
        if (limit <= TimeSpan.Zero || documents.Count == 0) return null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(limit);
        try
        {
            var scores = await reranker.Capability.RerankAsync(reranker.Provider, query, documents, deadline.Token);
            if (scores.Count != documents.Count || scores.Any(score => !double.IsFinite(score)))
                throw new ProviderProtocolException("The reranker returned an unusable score list.");
            return scores;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (logger?.IsEnabled(LogLevel.Warning) == true)
                logger.LogWarning("Reranking {Documents} documents for {Work} failed ({ExceptionType}); it goes on without the scores",
                    documents.Count, work, exception.GetType().Name);
            return null;
        }
    }
}
